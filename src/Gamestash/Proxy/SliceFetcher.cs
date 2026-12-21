using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace Gamestash.Proxy;

/// <summary>Everything needed to ask the real server for (part of) a URL.</summary>
public sealed record UpstreamRequest(ObjectKey Key, string PathAndQuery, IReadOnlyList<KeyValuePair<string, string[]>> Headers, int Port = 80);

public abstract record SliceResult;

/// <summary>
/// The slice is on disk. <see cref="FromCache"/>: it already was, nothing came from the internet.
/// <see cref="WholeObject"/>: the server ignored Range and returned the entire multi-slice file, which was committed atomically.
/// </summary>
public sealed record StoredSlice(long ObjectId, SliceLocation Location, long? Total, bool FromCache, bool WholeObject = false) : SliceResult;

/// <summary>The server answered with an error; passed on to the client as it is.</summary>
public sealed record FailedSlice(int Status, byte[] Body, string? ContentType,
    IReadOnlyList<KeyValuePair<string, string[]>>? Headers = null) : SliceResult;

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
    private const int MaxContinuations = 64;
    private const int MaxBusyRetries = 5;
    private const int ErrorBodyLimit = 256 * 1024;
    private const int MaxNoRangesEntries = 10_000;
    private static readonly string[] PreservedFailureHeaders = ["Location", "Retry-After", "WWW-Authenticate", "Content-Range", "Cache-Control"];

    /// <summary>How long a server may stay silent before the connection counts as broken (shorter in tests).</summary>
    internal static TimeSpan Stall { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Optional per-instance stall timeout override (avoids mutating static <see cref="Stall"/> in parallel tests).</summary>
    internal TimeSpan? StallOverride { get; set; }

    private TimeSpan EffectiveStall => StallOverride ?? Stall;

    /// <summary>After the cache's disk refused a write, new downloads go past the cache this long before storing is tried again.</summary>
    internal static TimeSpan StorageRetry { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long an uncacheable no-range URL is remembered before retrying range support.</summary>
    internal static TimeSpan NoRangesTtl { get; set; } = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<(string, string, long), Flight> _inflight = new();
    private readonly ConcurrentDictionary<(string, string), WholeFlight> _wholeInflight = new();
    private readonly ConcurrentDictionary<(string, string), long> _noRanges = new();
    private readonly ConcurrentDictionary<(string, string), long> _wholeObjects = new();
    private long _unstorableUntil;
    // enough parallel connections to fill a slow line, few enough not to look like an attack to a CDN
    private readonly SemaphoreSlim _parallel = new(32);

    public bool KnownUncacheable(ObjectKey key)
    {
        var k = (key.Ident, key.Uri);
        if (!_noRanges.TryGetValue(k, out var until)) return false;
        if (Environment.TickCount64 < until) return true;
        _noRanges.TryRemove(new KeyValuePair<(string, string), long>(k, until));
        return false;
    }

    private void MarkUncacheable(ObjectKey key) => MarkBounded(_noRanges, (key.Ident, key.Uri));

    private void MarkWholeObject(ObjectKey key) => MarkBounded(_wholeObjects, (key.Ident, key.Uri));

    private bool KnownWholeObject(ObjectKey key)
    {
        var k = (key.Ident, key.Uri);
        if (!_wholeObjects.TryGetValue(k, out var until)) return false;
        if (Environment.TickCount64 < until) return true;
        _wholeObjects.TryRemove(new KeyValuePair<(string, string), long>(k, until));
        return false;
    }

    private static void MarkBounded(ConcurrentDictionary<(string, string), long> map, (string, string) k)
    {
        var now = Environment.TickCount64;
        if (map.Count >= MaxNoRangesEntries)
        {
            foreach (var entry in map)
                if (now >= entry.Value) map.TryRemove(entry);
            if (map.Count >= MaxNoRangesEntries) map.Clear();
        }
        map[k] = now + (long)NoRangesTtl.TotalMilliseconds;
    }

    /// <summary>True while any slice or whole-object download for (<paramref name="ident"/>, <paramref name="uri"/>) is active.</summary>
    public bool IsInflight(string ident, string uri)
    {
        if (_wholeInflight.ContainsKey((ident, uri))) return true;
        foreach (var k in _inflight.Keys)
            if (k.Item1 == ident && k.Item2 == uri) return true;
        return false;
    }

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

    private sealed record WholeCommit(long ObjectId, IReadOnlyList<SliceLocation> Locations, long Total);

    private sealed class WholeFlight(Flight owner)
    {
        public Flight Owner { get; } = owner;
        public TaskCompletionSource<WholeCommit?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// The slice from the cache if it's there, else from the internet (shared with concurrent requests).
    /// <paramref name="throttle"/> paces a background fetch; client requests pass none and are never slowed.
    /// </summary>
    public Task<SliceResult> GetAsync(UpstreamRequest req, ObjectMeta? meta, long idx, IByteThrottle? throttle = null)
    {
        if (store.DatabaseCorrupt) return Task.FromResult<SliceResult>(new UnstorableSlice(store.WriteProblem!));
        if (meta is not null && store.FindSlice(meta.Id, idx, ident: req.Key.Ident, uri: req.Key.Uri) is { } loc)
            return Task.FromResult<SliceResult>(new StoredSlice(meta.Id, loc, meta.Total, FromCache: true));

        // the disk refused a write moments ago: nothing is downloaded only to be thrown away
        if (Environment.TickCount64 < Volatile.Read(ref _unstorableUntil))
            return Task.FromResult<SliceResult>(new UnstorableSlice(store.WriteProblem ?? "the cache can't store"));

        // if another flight is already downloading the whole no-range file for this object, share it instead of starting a duplicate download
        var objKey = (req.Key.Ident, req.Key.Uri);
        if (_wholeInflight.TryGetValue(objKey, out var activeWhole))
        {
            if (throttle is null) activeWhole.Owner.Lift();
            return JoinWholeAsync(req, idx, activeWhole, throttle);
        }

        // if this URL is known to return the whole multi-slice object on 200 OK, coalesce all concurrent slice misses on a single flight upfront
        if (KnownWholeObject(req.Key))
        {
            var probeFlight = new Flight(throttle);
            var candidate = new WholeFlight(probeFlight);
            var existingWhole = _wholeInflight.GetOrAdd(objKey, candidate);
            if (!ReferenceEquals(existingWhole, candidate))
            {
                probeFlight.Dispose();
                if (throttle is null) existingWhole.Owner.Lift();
                return JoinWholeAsync(req, idx, existingWhole, throttle);
            }
            return RunKnownWholeAsync(req, idx, probeFlight, candidate, objKey);
        }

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

    private async Task<SliceResult> JoinWholeAsync(UpstreamRequest req, long idx, WholeFlight activeWhole, IByteThrottle? throttle)
    {
        var committed = await activeWhole.Completion.Task;
        if (committed is not null)
        {
            if (idx >= 0 && idx < committed.Locations.Count)
                return new StoredSlice(committed.ObjectId, committed.Locations[(int)idx], committed.Total, FromCache: true, WholeObject: true);
            return new FailedSlice(416, [], null);
        }
        return await GetAsync(req, store.Find(req.Key.Ident, req.Key.Uri), idx, throttle);
    }

    private async Task<SliceResult> RunKnownWholeAsync(UpstreamRequest req, long idx, Flight flight, WholeFlight whole, (string, string) objKey)
    {
        try
        {
            var res = await Task.Run(() => FetchAsync(req, idx, flight, whole));
            return res;
        }
        finally
        {
            // remove from _wholeInflight BEFORE completing the TCS so waking waiters in JoinWholeAsync never re-read this completed entry
            _wholeInflight.TryRemove(new KeyValuePair<(string, string), WholeFlight>(objKey, whole));
            whole.Completion.TrySetResult(null);
        }
    }

    private async Task<SliceResult> FetchAsync(UpstreamRequest req, long idx, Flight flight, WholeFlight? ownedWhole = null)
    {
        // the app's lifetime, not the client's: a slice once started is finished and kept
        var ct = lifetime.ApplicationStopping;
        await _parallel.WaitAsync(ct);
        // a held-back download says nothing about how fast the line is: it doesn't count for learning it
        var counted = flight.Throttle is not { Limiting: true };
        if (counted) traffic.UpstreamStarted();
        var temp = store.NewTempFile();
        store.RegisterTemp(temp);
        try
        {
            var result = await DownloadAsync(req, idx, temp, flight, ct, ownedWhole);
            if (result is StoredSlice) store.WriteWorked();
            return result;
        }
        catch (CacheBusyException e)
        {
            // transient SQLITE_BUSY/SQLITE_LOCKED: pass this download through without poisoning _unstorableUntil for 30 s
            log.LogWarning("Cache database busy while storing {Host}{Uri} slice {Idx}: {Message}", req.Key.Host, req.Key.Uri, idx, e.Message);
            return new UnstorableSlice(e.Message);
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
            store.UnregisterTemp(temp);
            TryDelete(temp);
        }
    }

    /// <summary>Storing a slice failed on Gamestash's side (the disk, the index), not on the internet's.</summary>
    private sealed class CacheWriteException(Exception inner) : Exception(inner.Message, inner);

    /// <summary>SQLite stayed busy across retries: transient contention, not a broken disk.</summary>
    private sealed class CacheBusyException(Exception inner) : Exception(inner.Message, inner);

    private static bool IsSqliteBusy(Microsoft.Data.Sqlite.SqliteException e) => e.SqliteErrorCode is 5 or 6;

    private async Task<T> CommitWithBusyRetryAsync<T>(Func<T> commit, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return commit();
            }
            catch (Microsoft.Data.Sqlite.SqliteException e) when (IsSqliteBusy(e))
            {
                if (attempt >= MaxBusyRetries) throw new CacheBusyException(e);
                await Task.Delay(TimeSpan.FromMilliseconds(100 * (1 << (attempt - 1))), ct);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                throw new CacheWriteException(e);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // left behind in the temp folder, which is emptied periodically and at the next start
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

    private async Task<SliceResult> DownloadAsync(UpstreamRequest req, long idx, string temp, Flight flight, CancellationToken ct, WholeFlight? ownedWhole = null)
    {
        var start = idx * CacheStore.SliceSize;
        var end = start + CacheStore.SliceSize - 1;
        long got = 0;
        long? expected = null;
        SliceMeta? meta = null;
        var client = http.CreateClient(ClientName);
        FileStream? file = OpenTemp(temp);
        var failures = 0;
        var continuations = 0;
        try
        {
            while (true)
            {
                var ifRange = got > 0 ? meta?.ETag ?? meta?.LastModified : null;
                using var msg = Build(req, start + got, end, ifRange);
                HttpResponseMessage res;
                try
                {
                    using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    headerCts.CancelAfter(EffectiveStall);
                    res = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
                }
                catch (Exception e) when (IsNetwork(e) && !ct.IsCancellationRequested)
                {
                    if (++failures >= MaxAttempts) return Bad(req, e);
                    await Backoff(failures, ct);
                    continue;
                }

                var retry = false;
                var madeProgress = false;
                using (res)
                {
                    if (res.StatusCode == HttpStatusCode.PartialContent)
                    {
                        if (IsUncacheableResponse(res)) return new UncacheableSlice();
                        var range = res.Content.Headers.ContentRange;
                        if (range is null || range.From != start + got)
                        {
                            log.LogWarning("Unexpected range {Range} from {Host}{Uri}", range, req.Key.Host, req.Key.Uri);
                            return new FailedSlice(502, [], null);
                        }
                        if (range.Length is null)
                        {
                            // unknown total length (bytes x-y/*): cannot slice-cache safely, pass through uncached
                            return new UncacheableSlice();
                        }
                        if (range.Length.Value <= start)
                        {
                            log.LogWarning("Invalid range total {Range} for slice {Idx} of {Host}{Uri}", range, idx, req.Key.Host, req.Key.Uri);
                            return new FailedSlice(502, [], null);
                        }
                        if (meta is not null && MetaChanged(meta, res, range.Length))
                        {
                            // the file changed upstream mid-slice: restart cleanly from the beginning of the slice
                            if (++failures >= MaxAttempts) return new FailedSlice(502, [], null);
                            ResetTemp(ref file, temp);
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
                        if (IsUncacheableResponse(res)) return new UncacheableSlice();
                        // the server ignores ranges and sends the whole file
                        var length = res.Content.Headers.ContentLength;
                        if (length is null or < 0 || length > MaxWholeFile)
                        {
                            MarkUncacheable(req.Key);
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

                            var (whole, error) = await DownloadWholeSharedAsync(req, idx, res, length.Value, flight, ct, ownedWhole);
                            if (whole is not null) return whole;
                            if (++failures >= MaxAttempts) return Bad(req, error);
                            retry = true;
                        }
                        else
                        {
                            file ??= OpenTemp(temp);
                            if (got > 0)
                            {
                                // a resume answered with the whole (small) file: start the slice over instead of
                                // marking a file that fits in one slice as uncacheable
                                ResetTemp(ref file, temp);
                                got = 0;
                            }
                            meta = MetaOf(res, length);
                            expected = length;
                        }
                    }
                    else if (res.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        if (got > 0)
                        {
                            // file shrank upstream while resuming: restart cleanly from start of slice
                            if (++failures >= MaxAttempts) return new FailedSlice(502, [], null);
                            ResetTemp(ref file, temp);
                            got = 0;
                            meta = null;
                            expected = null;
                            continue;
                        }
                        // an empty file: one empty slice
                        var total = res.Content.Headers.ContentRange?.Length;
                        if (idx > 0 || total is not 0)
                            return new FailedSlice(416, await ReadLimited(res, EffectiveStall, ct), res.Content.Headers.ContentType?.ToString(), CaptureHeaders(res));
                        meta = MetaOf(res, 0);
                        expected = 0;
                    }
                    else
                    {
                        if ((int)res.StatusCode >= 500 && ++failures < MaxAttempts)
                        {
                            retry = true;
                        }
                        else
                        {
                            return new FailedSlice((int)res.StatusCode, await ReadLimited(res, EffectiveStall, ct), res.Content.Headers.ContentType?.ToString(), CaptureHeaders(res));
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
                            madeProgress = progress.Bytes > 0;
                        }
                        catch (Exception e) when (IsNetwork(e) && !ct.IsCancellationRequested)
                        {
                            // what arrived before the break is on disk: continue right after it
                            got += progress.Bytes;
                            if (++failures >= MaxAttempts) return Bad(req, e);
                            log.LogDebug("Resuming {Host}{Uri} slice {Idx} at {Got}", req.Key.Host, req.Key.Uri, idx, got);
                            retry = true;
                        }
                    }
                }

                if (retry)
                {
                    await Backoff(failures, ct);
                    continue;
                }

                if (got >= expected) break;
                // a CDN validly capped its 206 range response size and delivered bytes: continue immediately without error backoff
                if (madeProgress && ++continuations < MaxContinuations) continue;
                if (++failures >= MaxAttempts) return Bad(req, null);
                await Backoff(failures, ct);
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

        var (objectId, location) = await CommitWithBusyRetryAsync(() => store.Commit(req.Key, meta!, idx, temp, (int)got), ct);
        return new StoredSlice(objectId, location, meta!.Total, FromCache: false);
    }

    private void ResetTemp(ref FileStream? file, string temp)
    {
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
    }

    /// <summary>
    /// Coalesces concurrent whole-object downloads for the same (<c>ident</c>, <c>uri</c>) so read-ahead
    /// slices on a no-range server never trigger parallel duplicate full-file downloads.
    /// </summary>
    private async Task<(StoredSlice? Slice, Exception? Error)> DownloadWholeSharedAsync(
        UpstreamRequest req, long idx, HttpResponseMessage res, long length, Flight flight, CancellationToken ct, WholeFlight? ownedWhole = null)
    {
        MarkWholeObject(req.Key);
        var objKey = (req.Key.Ident, req.Key.Uri);
        var mine = ownedWhole ?? new WholeFlight(flight);
        var registeredHere = ownedWhole is null;
        if (registeredHere)
        {
            var existing = _wholeInflight.GetOrAdd(objKey, mine);
            if (!ReferenceEquals(existing, mine))
            {
                if (flight.Throttle is null) existing.Owner.Lift();
                var shared = await existing.Completion.Task;
                if (shared is not null)
                {
                    if (idx >= 0 && idx < shared.Locations.Count)
                        return (new StoredSlice(shared.ObjectId, shared.Locations[(int)idx], shared.Total, FromCache: true, WholeObject: true), null);
                    return (null, null);
                }
                return (null, null);
            }
        }

        try
        {
            var (commit, error) = await DownloadWholeAsync(req, res, length, flight, ct);
            if (commit is not null)
            {
                _wholeInflight.TryRemove(new KeyValuePair<(string, string), WholeFlight>(objKey, mine));
                mine.Completion.TrySetResult(commit);
                if (idx >= 0 && idx < commit.Locations.Count)
                    return (new StoredSlice(commit.ObjectId, commit.Locations[(int)idx], commit.Total, FromCache: false, WholeObject: true), null);
                return (null, null);
            }
            if (registeredHere)
            {
                _wholeInflight.TryRemove(new KeyValuePair<(string, string), WholeFlight>(objKey, mine));
                mine.Completion.TrySetResult(null);
            }
            return (null, error);
        }
        catch (Exception e)
        {
            if (registeredHere)
            {
                _wholeInflight.TryRemove(new KeyValuePair<(string, string), WholeFlight>(objKey, mine));
                mine.Completion.TrySetResult(null);
            }
            if (e is CacheWriteException or CacheBusyException or OperationCanceledException) throw;
            return (null, e);
        }
        finally
        {
            if (registeredHere)
            {
                _wholeInflight.TryRemove(new KeyValuePair<(string, string), WholeFlight>(objKey, mine));
                mine.Completion.TrySetResult(null);
            }
        }
    }

    /// <summary>
    /// Streams a no-range 200 OK response (larger than one slice, up to <see cref="MaxWholeFile"/>) into
    /// slice-sized temp files and commits them all atomically so callers never see a partial object.
    /// Returns <c>(null, error)</c> on network break or premature EOF after cleaning up all temp files.
    /// </summary>
    private async Task<(WholeCommit? Commit, Exception? Error)> DownloadWholeAsync(
        UpstreamRequest req, HttpResponseMessage res, long length, Flight flight, CancellationToken ct)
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
                    store.RegisterTemp(partPath);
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

            var (objectId, locations, _) = await CommitWithBusyRetryAsync(() => store.CommitMany(req.Key, MetaOf(res, length), parts), ct);
            committed = true;
            return (new WholeCommit(objectId, locations, length), null);
        }
        finally
        {
            foreach (var (_, p, _) in parts)
            {
                store.UnregisterTemp(p);
                if (!committed) TryDelete(p);
            }
        }
    }

    private static HttpRequestMessage Build(UpstreamRequest req, long from, long to, string? ifRange = null)
    {
        var authority = req.Port is > 0 and not 80 ? $"{req.Key.Host}:{req.Port}" : req.Key.Host;
        var msg = new HttpRequestMessage(HttpMethod.Get, $"http://{authority}{req.PathAndQuery}");
        foreach (var (name, values) in req.Headers) msg.Headers.TryAddWithoutValidation(name, values);
        msg.Headers.Range = new RangeHeaderValue(from, to);
        if (!string.IsNullOrEmpty(ifRange)) msg.Headers.TryAddWithoutValidation("If-Range", ifRange);
        msg.Headers.TryAddWithoutValidation(CacheProxy.LoopHeader, CacheProxy.Name);
        return msg;
    }

    private static SliceMeta MetaOf(HttpResponseMessage res, long? total) => new(
        total,
        res.Content.Headers.ContentType?.ToString(),
        res.Content.Headers.ContentEncoding.Count > 0 ? string.Join(", ", res.Content.Headers.ContentEncoding) : null,
        res.Content.Headers.LastModified?.ToString("R"),
        res.Headers.ETag?.ToString());

    private static bool MetaChanged(SliceMeta prev, HttpResponseMessage res, long? total)
    {
        if (prev.Total != total) return true;
        var etag = res.Headers.ETag?.ToString();
        if (prev.ETag is not null && etag is not null && !string.Equals(prev.ETag, etag, StringComparison.Ordinal)) return true;
        var lm = res.Content.Headers.LastModified?.ToString("R");
        if (prev.LastModified is not null && lm is not null && !string.Equals(prev.LastModified, lm, StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool IsUncacheableResponse(HttpResponseMessage res) =>
        res.Headers.CacheControl is { NoStore: true } or { Private: true } or { NoCache: true };

    private static IReadOnlyList<KeyValuePair<string, string[]>> CaptureHeaders(HttpResponseMessage res)
    {
        var list = new List<KeyValuePair<string, string[]>>();
        foreach (var name in PreservedFailureHeaders)
        {
            if (res.Headers.TryGetValues(name, out var hVals))
                list.Add(new(name, hVals.ToArray()));
            else if (res.Content.Headers.TryGetValues(name, out var cVals))
                list.Add(new(name, cVals.ToArray()));
        }
        return list;
    }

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
                stall.CancelAfter(EffectiveStall);
                var n = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, max - progress.Bytes)), stall.Token);
                // disarm immediately so slow disk writes or prefill pacing never trigger a false server-stall timeout
                stall.CancelAfter(Timeout.InfiniteTimeSpan);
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
    private static async Task<byte[]> ReadLimited(HttpResponseMessage res, TimeSpan stallTimeout, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            timeout.CancelAfter(stallTimeout);
            await using var s = await res.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[16 * 1024];
            while (ms.Length < ErrorBodyLimit)
            {
                timeout.CancelAfter(stallTimeout);
                var n = await s.ReadAsync(buffer, timeout.Token);
                if (n == 0) break;
                ms.Write(buffer, 0, n);
            }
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

    private static bool IsNetwork(Exception e) => e is HttpRequestException or IOException or UpstreamException or OperationCanceledException;

    private static Task Backoff(int attempt, CancellationToken ct) => Task.Delay(TimeSpan.FromMilliseconds(250 * attempt * attempt), ct);
}
