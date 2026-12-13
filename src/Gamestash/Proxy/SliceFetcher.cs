using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace Gamestash.Proxy;

/// <summary>Everything needed to ask the real server for (part of) a URL.</summary>
public sealed record UpstreamRequest(ObjectKey Key, string PathAndQuery, IReadOnlyList<KeyValuePair<string, string[]>> Headers);

public abstract record SliceResult;

/// <summary>
/// The slice is on disk. <see cref="FromCache"/>: it already was, nothing came from the internet.
/// <see cref="WholeObject"/>: the server ignored Range and returned the entire multi-slice file, which was committed atomically.
/// </summary>
public sealed record StoredSlice(long ObjectId, SliceLocation Location, long? Total, bool FromCache, bool WholeObject = false) : SliceResult;

/// <summary>The server answered with an error; passed on to the client as it is.</summary>
public sealed record FailedSlice(int Status, byte[] Body, string? ContentType) : SliceResult;

/// <summary>The server doesn't do ranges for a file with unknown length or larger than <see cref="SliceFetcher.MaxWholeFile"/>: such URLs are passed through uncached.</summary>
public sealed record UncacheableSlice : SliceResult;

/// <summary>
/// The cache can't store the slice right now (disk full or read-only, folder gone, index not writable):
/// the request goes past the cache instead, so PCs still get their download, only not cached.
/// </summary>
public sealed record UnstorableSlice(string Reason) : SliceResult;

/// <summary>
/// Paces a background download (prefill) so it leaves the line to others. Bytes are paid after they are
/// read: <see cref="WaitAsync"/> returns once the budget allows the next read.
/// </summary>
public interface IByteThrottle
{
    /// <summary>Currently holding downloads back (then they say nothing about the line's own speed).</summary>
    bool Limiting { get; }

    ValueTask WaitAsync(long bytes, CancellationToken ct);
}

/// <summary>
/// Gets slices from the internet. Concurrent requests for the same slice share one download (several PCs
/// installing the same game at once cost the line only once). A started slice is always finished and
/// stored, even if the PC that asked has gone. A broken connection continues where it stopped.
/// </summary>
public sealed class SliceFetcher(CacheStore store, Traffic traffic, IHttpClientFactory http, IHostApplicationLifetime lifetime, ILogger<SliceFetcher> log)
{
    public const string ClientName = "upstream-cache";
    /// <summary>Maximum size of a no-range 200 OK response that will be downloaded whole and split into cache slices.</summary>
    public const long MaxWholeFile = 16L << 20;
    private const int MaxAttempts = 4;
    private const int ErrorBodyLimit = 256 * 1024;
    /// <summary>How long a server may stay silent before the connection counts as broken (shorter in tests).</summary>
    internal static TimeSpan Stall { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>After the cache's disk refused a write, new downloads go past the cache this long before storing is tried again.</summary>
    internal static TimeSpan StorageRetry { get; set; } = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<(string, string, long), Flight> _inflight = new();
    private readonly ConcurrentDictionary<(string, string), byte> _noRanges = new();
    private long _unstorableUntil;
    // enough parallel connections to fill a slow line, few enough not to look like an attack to a CDN
    private readonly SemaphoreSlim _parallel = new(32);

    public bool KnownUncacheable(ObjectKey key) => _noRanges.ContainsKey((key.Ident, key.Uri));

    /// <summary>
    /// One slice on its way from the internet, shared by everyone who asks for it meanwhile. A throttled
    /// flight (prefill) loses its throttle the moment an unthrottled caller (a PC) joins: from then on it
    /// runs at full speed, so a PC never waits at prefill pace for a slice the prefill happened to start.
    /// </summary>
    private sealed class Flight(IByteThrottle? throttle) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _lifted = new();
        private bool _disposed;
        public Lazy<Task<SliceResult>> Task = null!;
        public volatile IByteThrottle? Throttle = throttle;
        public CancellationToken Lifted => _lifted.Token;

        public void Lift()
        {
            if (Throttle is null) return;
            lock (_gate)
            {
                if (_disposed || Throttle is null) return;
                Throttle = null;
                _lifted.Cancel();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _lifted.Dispose();
            }
        }
    }

    /// <summary>
    /// The slice from the cache if it's there, else from the internet (shared with concurrent requests).
    /// <paramref name="throttle"/> paces a background fetch; client requests pass none and are never slowed.
    /// </summary>
    public Task<SliceResult> GetAsync(UpstreamRequest req, ObjectMeta? meta, long idx, IByteThrottle? throttle = null)
    {
        if (meta is not null && store.FindSlice(meta.Id, idx) is { } loc)
            return Task.FromResult<SliceResult>(new StoredSlice(meta.Id, loc, meta.Total, FromCache: true));

        // the disk refused a write moments ago: nothing is downloaded only to be thrown away
        if (Environment.TickCount64 < Volatile.Read(ref _unstorableUntil))
            return Task.FromResult<SliceResult>(new UnstorableSlice(store.WriteProblem ?? "the cache can't store"));

        var key = (req.Key.Ident, req.Key.Uri, idx);
        var flight = _inflight.GetOrAdd(key, _ =>
        {
            var f = new Flight(throttle);
            f.Task = new Lazy<Task<SliceResult>>(() => Task.Run(() => FetchAsync(req, idx, f)));
            return f;
        });
        if (throttle is null) flight.Lift();
        var task = flight.Task.Value;
        if (!task.IsCompleted)
            task.ContinueWith(_ => _inflight.TryRemove(new KeyValuePair<(string, string, long), Flight>(key, flight)),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        else
            _inflight.TryRemove(new KeyValuePair<(string, string, long), Flight>(key, flight));
        return task;
    }

    private async Task<SliceResult> FetchAsync(UpstreamRequest req, long idx, Flight flight)
    {
        // the app's lifetime, not the client's: a slice once started is finished and kept
        var ct = lifetime.ApplicationStopping;
        await _parallel.WaitAsync(ct);
        // a held-back download says nothing about how fast the line is: it doesn't count for learning it
        var counted = flight.Throttle is not { Limiting: true };
        if (counted) traffic.UpstreamStarted();
        var temp = store.NewTempFile();
        try
        {
            var result = await DownloadAsync(req, idx, temp, flight, ct);
            if (result is StoredSlice) store.WriteWorked();
            return result;
        }
        catch (CacheWriteException e)
        {
            Volatile.Write(ref _unstorableUntil, Environment.TickCount64 + (long)StorageRetry.TotalMilliseconds);
            store.WriteFailed(e.InnerException ?? e);
            return new UnstorableSlice(e.Message);
        }
        finally
        {
            if (counted) traffic.UpstreamEnded();
            _parallel.Release();
            flight.Dispose();
            TryDelete(temp);
        }
    }

    /// <summary>Storing a slice failed on Gamestash's side (the disk, the index), not on the internet's.</summary>
    private sealed class CacheWriteException(Exception inner) : Exception(inner.Message, inner);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // left behind in the temp folder, which is emptied at the next start
        }
    }

    /// <summary>The temp file for a slice; its folder is made again if it went away, as long as the cache folder is there.</summary>
    private FileStream OpenTemp(string temp)
    {
        FileStream Open() => new(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
        try
        {
            try
            {
                return Open();
            }
            catch (DirectoryNotFoundException) when (Directory.Exists(store.Root))
            {
                Directory.CreateDirectory(store.TempDir);
                return Open();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CacheWriteException(e);
        }
    }

    private async Task<SliceResult> DownloadAsync(UpstreamRequest req, long idx, string temp, Flight flight, CancellationToken ct)
    {
        var start = idx * CacheStore.SliceSize;
        var end = start + CacheStore.SliceSize - 1;
        long got = 0;
        long? expected = null;
        SliceMeta? meta = null;
        var client = http.CreateClient(ClientName);
        FileStream? file = OpenTemp(temp);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                using var msg = Build(req, start + got, end);
                HttpResponseMessage res;
                try
                {
                    res = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ct);
                }
                catch (Exception e) when (IsNetwork(e) && !ct.IsCancellationRequested)
                {
                    if (attempt >= MaxAttempts) return Bad(req, e);
                    await Backoff(attempt, ct);
                    continue;
                }

                var retry = false;
                using (res)
                {
                    if (res.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var range = res.Content.Headers.ContentRange;
                        if (range?.From != start + got || range.Length is null)
                        {
                            log.LogWarning("Unexpected range {Range} from {Host}{Uri}", range, req.Key.Host, req.Key.Uri);
                            return new FailedSlice(502, [], null);
                        }
                        if (meta is not null && meta.Total != range.Length)
                        {
                            // the file changed upstream mid-slice: restart cleanly from the beginning of the slice
                            if (attempt >= MaxAttempts) return new FailedSlice(502, [], null);
                            file ??= OpenTemp(temp);
                            try
                            {
                                file.SetLength(0);
                                file.Position = 0;
                            }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                            {
                                throw new CacheWriteException(e);
                            }
                            got = 0;
                            meta = null;
                            expected = null;
                            continue;
                        }
                        meta ??= MetaOf(res, range.Length);
                        expected ??= Math.Min(CacheStore.SliceSize, range.Length.Value - start);
                    }
                    else if (res.StatusCode == HttpStatusCode.OK)
                    {
                        // the server ignores ranges and sends the whole file
                        var length = res.Content.Headers.ContentLength;
                        if (length is null or < 0 || length > MaxWholeFile)
                        {
                            _noRanges.TryAdd((req.Key.Ident, req.Key.Uri), 0);
                            return new UncacheableSlice();
                        }
                        if (length == 0 ? idx > 0 : start >= length) return new FailedSlice(416, [], null);
                        if (length > CacheStore.SliceSize)
                        {
                            if (file is not null)
                            {
                                try { await file.DisposeAsync(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                                file = null;
                            }
                            got = 0;
                            meta = null;
                            expected = null;

                            var (whole, error) = await DownloadWholeAsync(req, idx, res, length.Value, flight, ct);
                            if (whole is not null) return whole;
                            if (attempt >= MaxAttempts) return Bad(req, error);
                            retry = true;
                        }
                        else
                        {
                            file ??= OpenTemp(temp);
                            if (got > 0)
                            {
                                // a resume answered with the whole (small) file: start the slice over instead of
                                // marking a file that fits in one slice as uncacheable
                                try
                                {
                                    file.SetLength(0);
                                    file.Position = 0;
                                }
                                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                                {
                                    throw new CacheWriteException(e);
                                }
                                got = 0;
                            }
                            meta = MetaOf(res, length);
                            expected = length;
                        }
                    }
                    else if (res.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && got == 0)
                    {
                        // an empty file: one empty slice
                        var total = res.Content.Headers.ContentRange?.Length;
                        if (idx > 0 || total is not 0) return new FailedSlice(416, [], null);
                        meta = MetaOf(res, 0);
                        expected = 0;
                    }
                    else
                    {
                        if ((int)res.StatusCode >= 500 && attempt < MaxAttempts)
                        {
                            retry = true;
                        }
                        else
                        {
                            return new FailedSlice((int)res.StatusCode, await ReadLimited(res, ct), res.Content.Headers.ContentType?.ToString());
                        }
                    }

                    if (!retry)
                    {
                        file ??= OpenTemp(temp);
                        var progress = new Progress();
                        try
                        {
                            await using var body = await res.Content.ReadAsStreamAsync(ct);
                            await CopyAsync(body, file, expected!.Value - got, progress, flight, ct);
                            got += progress.Bytes;
                        }
                        catch (Exception e) when (IsNetwork(e) && !ct.IsCancellationRequested)
                        {
                            // what arrived before the break is on disk: continue right after it
                            got += progress.Bytes;
                            if (attempt >= MaxAttempts) return Bad(req, e);
                            log.LogDebug("Resuming {Host}{Uri} slice {Idx} at {Got}", req.Key.Host, req.Key.Uri, idx, got);
                            retry = true;
                        }
                    }
                }

                if (retry)
                {
                    await Backoff(attempt, ct);
                    continue;
                }

                if (got >= expected) break;
                if (attempt >= MaxAttempts) return Bad(req, null);
                await Backoff(attempt, ct);
            }

            try
            {
                await file!.FlushAsync(ct);
                await file.DisposeAsync();
                file = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new CacheWriteException(e);
            }
        }
        finally
        {
            // given up or failed: the file is only closed, never committed, so a failing close doesn't matter
            if (file is not null)
                try { await file.DisposeAsync(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        try
        {
            var (objectId, location) = store.Commit(req.Key, meta!, idx, temp, (int)got);
            return new StoredSlice(objectId, location, meta!.Total, FromCache: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            throw new CacheWriteException(e);
        }
    }

    /// <summary>
    /// Streams a no-range 200 OK response (larger than one slice, up to <see cref="MaxWholeFile"/>) into
    /// slice-sized temp files and commits them all atomically so callers never see a partial object.
    /// Returns <c>(null, error)</c> on network break or premature EOF after cleaning up all temp files.
    /// </summary>
    private async Task<(StoredSlice? Slice, Exception? Error)> DownloadWholeAsync(
        UpstreamRequest req, long idx, HttpResponseMessage res, long length, Flight flight, CancellationToken ct)
    {
        var parts = new List<(long Idx, string TempFile, int Size)>();
        var committed = false;
        try
        {
            try
            {
                await using var body = await res.Content.ReadAsStreamAsync(ct);
                for (long sliceIdx = 0; sliceIdx * CacheStore.SliceSize < length; sliceIdx++)
                {
                    var sliceLen = (int)Math.Min(CacheStore.SliceSize, length - sliceIdx * CacheStore.SliceSize);
                    var partPath = store.NewTempFile();
                    parts.Add((sliceIdx, partPath, sliceLen));
                    var partFile = OpenTemp(partPath);
                    var partClosed = false;
                    try
                    {
                        var progress = new Progress();
                        await CopyAsync(body, partFile, sliceLen, progress, flight, ct);
                        if (progress.Bytes < sliceLen)
                        {
                            log.LogDebug("Truncated whole response for {Host}{Uri} at slice {Idx} ({Got}/{Expected})",
                                req.Key.Host, req.Key.Uri, sliceIdx, progress.Bytes, sliceLen);
                            return (null, null);
                        }
                        try
                        {
                            await partFile.FlushAsync(ct);
                            await partFile.DisposeAsync();
                            partClosed = true;
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            throw new CacheWriteException(e);
                        }
                    }
                    finally
                    {
                        if (!partClosed)
                            try { await partFile.DisposeAsync(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }
                }
            }
            catch (Exception e) when (IsNetwork(e) && !ct.IsCancellationRequested)
            {
                log.LogDebug("Retrying whole response for {Host}{Uri}: {Message}", req.Key.Host, req.Key.Uri, e.Message);
                return (null, e);
            }

            try
            {
                var (objectId, locations) = store.CommitMany(req.Key, MetaOf(res, length), parts);
                committed = true;
                return (new StoredSlice(objectId, locations[(int)idx], length, FromCache: false, WholeObject: true), null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                throw new CacheWriteException(e);
            }
        }
        finally
        {
            if (!committed)
                foreach (var (_, p, _) in parts) TryDelete(p);
        }
    }

    private static HttpRequestMessage Build(UpstreamRequest req, long from, long to)
    {
        var msg = new HttpRequestMessage(HttpMethod.Get, $"http://{req.Key.Host}{req.PathAndQuery}");
        foreach (var (name, values) in req.Headers) msg.Headers.TryAddWithoutValidation(name, values);
        msg.Headers.Range = new RangeHeaderValue(from, to);
        msg.Headers.TryAddWithoutValidation(CacheProxy.LoopHeader, CacheProxy.Name);
        return msg;
    }

    private static SliceMeta MetaOf(HttpResponseMessage res, long? total) => new(
        total,
        res.Content.Headers.ContentType?.ToString(),
        res.Content.Headers.ContentEncoding.Count > 0 ? string.Join(", ", res.Content.Headers.ContentEncoding) : null,
        res.Content.Headers.LastModified?.ToString("R"));

    /// <summary>
    /// Copies up to <paramref name="max"/> bytes, counting as it goes, so a break leaves an exact count of what
    /// is on disk. A server that goes quiet for 30 s counts as a broken connection.
    /// </summary>
    private sealed class Progress
    {
        public long Bytes;
    }

    private async Task CopyAsync(Stream from, Stream to, long max, Progress progress, Flight flight, CancellationToken ct)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 16);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (progress.Bytes < max)
            {
                stall.CancelAfter(Stall);
                var n = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, max - progress.Bytes)), stall.Token);
                if (n == 0) break;
                try
                {
                    await to.WriteAsync(buffer.AsMemory(0, n), ct);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // the disk, not the line: no point in asking the server again
                    throw new CacheWriteException(e);
                }
                progress.Bytes += n;
                traffic.Upstream(n);
                if (flight.Throttle is { } throttle) await PaceAsync(throttle, n, flight, ct);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("The server stopped sending");
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Waits for the throttle, or not at all once a PC has joined the flight.</summary>
    private static async Task PaceAsync(IByteThrottle throttle, int bytes, Flight flight, CancellationToken ct)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, flight.Lifted);
        try
        {
            await throttle.WaitAsync(bytes, both.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // lifted: carry on at full speed
        }
    }

    /// <summary>The start of an error answer, passed on to the client; what doesn't arrive is left out.</summary>
    private static async Task<byte[]> ReadLimited(HttpResponseMessage res, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        try
        {
            await using var s = await res.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[16 * 1024];
            int n;
            while (ms.Length < ErrorBodyLimit && (n = await s.ReadAsync(buffer, ct)) > 0) ms.Write(buffer, 0, n);
        }
        catch (Exception e) when (IsNetwork(e) && !ct.IsCancellationRequested)
        {
            // the error status alone says enough
        }
        return ms.ToArray();
    }

    private FailedSlice Bad(UpstreamRequest req, Exception? e)
    {
        log.LogInformation("Upstream failed for {Host}{Uri}: {Message}", req.Key.Host, req.Key.Uri, e?.Message ?? "incomplete");
        return new FailedSlice(502, [], null);
    }

    private static bool IsNetwork(Exception e) => e is HttpRequestException or IOException or UpstreamException or TaskCanceledException;

    private static Task Backoff(int attempt, CancellationToken ct) => Task.Delay(TimeSpan.FromMilliseconds(250 * attempt * attempt), ct);
}
