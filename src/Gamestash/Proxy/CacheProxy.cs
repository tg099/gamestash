using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Gamestash.Proxy;

/// <summary>
/// Port 80: what the LanCache DNS sends here. Behaves like LanCache (lancachenet/monolithic) towards the
/// clients: same cache key (Steam by user agent, everything else by host), 1 MiB slices, the same
/// exceptions, loop protection and heartbeat. Cached slices are sent straight from the file.
/// </summary>
public sealed partial class CacheProxy(
    CacheStore store,
    SliceFetcher fetcher,
    Passthrough passthrough,
    CacheDomains domains,
    UnknownHosts unknown,
    Traffic traffic,
    ICacheGuard guard,
    ILogger<CacheProxy> log)
{
    public const string Name = "gamestash";
    public const string LoopHeader = "X-LanCache-Processed-By";
    private const int ReadAhead = 8;

    private static readonly HashSet<string> SkipHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Range", "If-Range", "If-Match", "If-None-Match", "If-Modified-Since", "If-Unmodified-Since",
        "Accept-Encoding", "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authorization", "TE", "Trailer",
        "Transfer-Encoding", "Upgrade", "Content-Length", LoopHeader, "X-Forwarded-For", "X-Forwarded-Proto", "X-Real-IP",
    };

    // exceptions copied from LanCache: version files and manifests that change under the same URL
    [GeneratedRegex(@"^.+(releaselisting_.*|\.version)$|^/latest64|(authrootstl|pinrulesstl|disallowedcertstl)\.cab$|^/server-status$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NeverCache();

    [GeneratedRegex(@"Valve/Steam HTTP Client 1\.0", RegexOptions.CultureInvariant)]
    private static partial Regex SteamAgent();

    public async Task HandleAsync(HttpContext ctx)
    {
        var req = ctx.Request;
        var host = req.Host.Host.ToLowerInvariant();
        ctx.Response.Headers[LoopHeader] = Name;

        // also the health check for Technitium's Failover app: if the cache folder is gone (disk missing,
        // pool not mounted), say so, and the DNS sends clients straight to the internet instead
        if (req.Path == "/lancache-heartbeat")
        {
            ctx.Response.StatusCode = Directory.Exists(store.Root) ? StatusCodes.Status204NoContent : StatusCodes.Status503ServiceUnavailable;
            return;
        }
        // a request that already went through Gamestash: the DNS sent it back here
        if (req.Headers[LoopHeader].ToString().Contains(Name, StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status508LoopDetected;
            return;
        }
        if (host.Length == 0)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var rawTarget = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget is { Length: > 0 } raw && raw[0] == '/'
            ? raw
            : req.PathBase + req.Path + req.QueryString;
        var q = rawTarget.IndexOf('?');
        var uri = q >= 0 ? rawTarget[..q] : rawTarget;
        var client = ctx.Connection.RemoteIpAddress?.MapToIPv4().ToString() ?? "?";

        // Steam finds the cache through lancache.steamcontent.com, then asks with the real content server
        // as host: it's recognised by its user agent, like LanCache does
        var isSteam = SteamAgent().IsMatch(req.Headers.UserAgent.ToString());
        var service = isSteam ? "steam" : domains.ServiceOf(host);
        if (service is null)
        {
            if (!unknown.ShouldCache(host))
            {
                await passthrough.ForwardAsync(ctx, host, rawTarget, bytes => traffic.Unknown(host, bytes));
                return;
            }
            service = "other";
        }

        var isRead = HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method);
        // first part of the cache key, as LanCache builds it: "steam" for Steam's user agent, the platform's
        // name for a host on the cache-domains list (LanCache generates its maps from that list), else the
        // host. One file from several CDN hosts of a platform is stored once, and LanCache's cache can be
        // taken over as it is (Import/)
        var ident = isSteam ? "steam" : service == "other" ? host : service;
        var key = new ObjectKey(ident, uri, service, host);

        using var scope = traffic.Begin(client, service, host, uri);
        if (!isRead || NeverCache().IsMatch(uri) || fetcher.KnownUncacheable(key))
        {
            await passthrough.ForwardAsync(ctx, host, rawTarget, scope.Miss);
            return;
        }

        // a file Gamestash put together itself that this PC asks for again right away: the PC didn't
        // take it. It is dropped and comes from the internet like any miss.
        if (guard.Refetch(key, client) && store.Find(key.Ident, key.Uri) is { } doubted)
        {
            log.LogWarning("{Client} asked again for {Uri}, which was rebuilt from a PC's files: loading it from the internet", client, uri);
            store.Delete([doubted.Id]);
        }

        var upstream = new UpstreamRequest(key, rawTarget, ForwardHeaders(req));
        try
        {
            await ServeAsync(ctx, key, upstream, scope);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // the PC went away; slices already on their way are still finished and kept
        }
    }

    private async Task ServeAsync(HttpContext ctx, ObjectKey key, UpstreamRequest upstream, Traffic.Scope scope)
    {
        var meta = store.Find(key.Ident, key.Uri);
        long? total = meta?.Total;
        SliceResult? first = null;
        if (total is null)
        {
            // the first slice tells how large the whole file is
            first = await fetcher.GetAsync(upstream, meta, 0);
            switch (first)
            {
                case UncacheableSlice:
                    await passthrough.ForwardAsync(ctx, key.Host, upstream.PathAndQuery, scope.Miss);
                    return;
                case FailedSlice f:
                    await WriteFailure(ctx, f);
                    return;
            }
            meta = store.Find(key.Ident, key.Uri);
            total = ((StoredSlice)first).Total ?? meta?.Total;
            if (total is null || meta is null)
            {
                await WriteFailure(ctx, new FailedSlice(502, [], null));
                return;
            }
        }

        var res = ctx.Response;
        var range = RequestedRange(ctx.Request, total.Value);
        if (range is null)
        {
            res.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            res.Headers.ContentRange = $"bytes */{total}";
            return;
        }
        var (from, to) = range.Value;
        var partial = ctx.Request.Headers.Range.Count > 0 && (from > 0 || to < total - 1);
        res.StatusCode = partial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
        if (partial) res.Headers.ContentRange = $"bytes {from}-{to}/{total}";
        res.ContentLength = total == 0 ? 0 : to - from + 1;
        res.Headers.AcceptRanges = "bytes";
        if (meta!.ContentType is { } type) res.ContentType = type;
        if (meta.ContentEncoding is { } enc) res.Headers.ContentEncoding = enc;
        if (meta.LastModified is { } lm) res.Headers.LastModified = lm;
        if (HttpMethods.IsHead(ctx.Request.Method) || total == 0) return;

        var firstSlice = from / CacheStore.SliceSize;
        var lastSlice = to / CacheStore.SliceSize;
        var window = new Queue<(long Idx, Task<SliceResult> Task)>();
        var next = firstSlice;
        void Fill()
        {
            while (next <= lastSlice && window.Count < ReadAhead)
            {
                var idx = next++;
                window.Enqueue((idx, idx == 0 && first is not null ? Task.FromResult(first) : fetcher.GetAsync(upstream, meta, idx)));
            }
        }

        Fill();
        while (window.Count > 0)
        {
            var (idx, task) = window.Dequeue();
            Fill();
            var slice = await task.WaitAsync(ctx.RequestAborted);
            if (slice is not StoredSlice stored)
            {
                // headers are out already: all that's left is to cut the connection, the client retries
                log.LogInformation("Slice {Idx} of {Host}{Uri} failed mid-transfer", idx, key.Host, key.Uri);
                ctx.Abort();
                return;
            }
            var sliceStart = idx * CacheStore.SliceSize;
            var offset = Math.Max(from, sliceStart) - sliceStart;
            var count = Math.Min(to, sliceStart + stored.Location.Size - 1) - (sliceStart + offset) + 1;
            if (!await SendSlice(ctx, meta.Id, idx, stored, offset, count))
            {
                // the file vanished between lookup and read: fetch it once more
                var again = await fetcher.GetAsync(upstream, null, idx);
                if (again is not StoredSlice retry || !await SendSlice(ctx, meta.Id, idx, retry, offset, count))
                {
                    ctx.Abort();
                    return;
                }
                stored = retry;
            }
            if (stored.FromCache) scope.Hit(count);
            else scope.Miss(count);
        }
    }

    private async Task<bool> SendSlice(HttpContext ctx, long objectId, long idx, StoredSlice slice, long offset, long count)
    {
        try
        {
            await ctx.Response.SendFileAsync(slice.Location.Path, slice.Location.Offset + offset, count, ctx.RequestAborted);
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            store.Forget(objectId, idx);
            return false;
        }
    }

    /// <summary>The single byte range asked for, the whole file without a Range header, null if unsatisfiable.</summary>
    internal static (long From, long To)? RequestedRange(HttpRequest req, long total)
    {
        var header = req.Headers.Range.ToString();
        if (total == 0) return (0, -1);
        if (string.IsNullOrEmpty(header) || !RangeHeaderValue.TryParse(header, out var parsed)
            || !string.Equals(parsed.Unit.Value, "bytes", StringComparison.OrdinalIgnoreCase) || parsed.Ranges.Count != 1)
            return (0, total - 1); // no range, or several: the whole file (allowed by RFC 9110)
        var r = parsed.Ranges.First();
        long from, to;
        if (r.From is null)
        {
            if (r.To is null or 0) return null;
            from = Math.Max(0, total - r.To.Value);
            to = total - 1;
        }
        else
        {
            from = r.From.Value;
            to = Math.Min(r.To ?? total - 1, total - 1);
        }
        return from >= total || from > to ? null : (from, to);
    }

    private static List<KeyValuePair<string, string[]>> ForwardHeaders(HttpRequest req)
    {
        var list = new List<KeyValuePair<string, string[]>>();
        foreach (var (name, values) in req.Headers)
            if (!SkipHeaders.Contains(name)) list.Add(new(name, values.ToArray()!));
        return list;
    }

    private static async Task WriteFailure(HttpContext ctx, FailedSlice f)
    {
        ctx.Response.StatusCode = f.Status;
        if (f.ContentType is not null) ctx.Response.ContentType = f.ContentType;
        if (f.Body.Length > 0) await ctx.Response.Body.WriteAsync(f.Body, ctx.RequestAborted);
    }
}
