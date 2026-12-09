using System.Net;

namespace Gamestash.Proxy;

/// <summary>
/// Looks at every cache hit before it is served: true means "don't trust the cached copy, fetch it
/// again" (see the Steam reverse import, whose rebuilt chunks a PC might reject).
/// </summary>
public interface ICacheGuard
{
    bool Refetch(ObjectKey key, string client);
}

public sealed class NoCacheGuard : ICacheGuard
{
    public bool Refetch(ObjectKey key, string client) => false;
}

/// <summary>A file asked for through the cache could not be had.</summary>
public sealed class CacheFileException(string message, int status = 502) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Small files (manifests, configs, index files) read through the cache, exactly as a PC would ask for
/// them: what is fetched for Gamestash's own planning is then also cached for the PCs.
/// </summary>
public sealed class CacheFiles(CacheStore store, SliceFetcher fetcher)
{
    public static string UriOf(string pathAndQuery)
    {
        var q = pathAndQuery.IndexOf('?');
        return q >= 0 ? pathAndQuery[..q] : pathAndQuery;
    }

    /// <summary>The whole file, from the cache or the internet. Refuses files over <paramref name="maxBytes"/>.</summary>
    public async Task<byte[]> GetAsync(string service, string ident, string host, string pathAndQuery,
        IReadOnlyList<KeyValuePair<string, string[]>> headers, long maxBytes, CancellationToken ct)
    {
        var uri = UriOf(pathAndQuery);
        // already there: read it without counting as a use (that is what PCs do)
        if (TryCached(ident, uri, maxBytes) is { } cached) return cached;
        var key = new ObjectKey(ident, uri, service, host);
        var req = new UpstreamRequest(key, pathAndQuery, headers);
        var first = await fetcher.GetAsync(req, store.Find(ident, uri), 0).WaitAsync(ct);
        var s0 = Stored(first, host, uri);
        var total = s0.Total ?? store.Find(ident, uri)?.Total ?? throw new CacheFileException($"{host}{uri}: size unknown");
        if (total < 0 || total > maxBytes) throw new CacheFileException($"{host}{uri}: {total} bytes is more than expected");
        var buf = new byte[total];
        var count = total == 0 ? 0 : (total + CacheStore.SliceSize - 1) / CacheStore.SliceSize;
        for (long idx = 0; idx < count; idx++)
        {
            var s = idx == 0 ? s0 : Stored(await fetcher.GetAsync(req, store.Find(ident, uri), idx).WaitAsync(ct), host, uri);
            // the file changed on the server between two slices: its parts no longer add up
            var at = idx * CacheStore.SliceSize;
            var expected = (int)Math.Min(CacheStore.SliceSize, total - at);
            if (s.Total is { } t && t != total || s.Location.Size != expected)
                throw new CacheFileException($"{host}{uri}: changed while it was being loaded");
            Read(s.Location, buf.AsSpan((int)at, expected));
        }
        return buf;
    }

    /// <summary>The whole file if it is completely in the cache, else null. Never goes to the internet.</summary>
    public byte[]? TryCached(string ident, string uri, long maxBytes)
    {
        var meta = store.Find(ident, uri);
        if (meta?.Total is not { } total || total < 0 || total > maxBytes) return null;
        var buf = new byte[total];
        var count = total == 0 ? 0 : (total + CacheStore.SliceSize - 1) / CacheStore.SliceSize;
        for (long idx = 0; idx < count; idx++)
        {
            if (store.FindSlice(meta.Id, idx, touch: false) is not { } loc) return null;
            var at = idx * CacheStore.SliceSize;
            var expected = (int)Math.Min(CacheStore.SliceSize, total - at);
            if (loc.Size != expected) return null;
            try
            {
                Read(loc, buf.AsSpan((int)at, expected));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        return buf;
    }

    private static StoredSlice Stored(SliceResult r, string host, string uri) => r switch
    {
        StoredSlice s => s,
        FailedSlice f => throw new CacheFileException($"{host}{uri}: HTTP {f.Status}", f.Status),
        UnstorableSlice u => throw new CacheFileException($"{host}{uri}: the cache can't store it ({u.Reason})", StatusCodes.Status507InsufficientStorage),
        _ => throw new CacheFileException($"{host}{uri}: the server doesn't send it in parts", (int)HttpStatusCode.BadGateway),
    };

    private static void Read(SliceLocation loc, Span<byte> into)
    {
        using var handle = File.OpenHandle(loc.Path);
        var done = 0;
        while (done < into.Length)
        {
            var n = RandomAccess.Read(handle, into[done..], loc.Offset + done);
            if (n == 0) throw new IOException($"{loc.Path} is shorter than expected");
            done += n;
        }
    }
}
