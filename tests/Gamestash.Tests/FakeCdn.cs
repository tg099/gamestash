using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Gamestash.Tests;

/// <summary>
/// A stand-in for a game CDN on a random local port. Files have deterministic content, so what comes back
/// through the cache can be checked byte for byte.
///   /file/{size}              range support (206), like real CDNs
///   /norange/{size}           ignores Range, always the whole file (200 with Content-Length)
///   /norange-slow/{size}      ignores Range, waits a moment before answering (for shared downloads)
///   /norange-broken/{size}    ignores Range, first answer aborts past 1 MiB (for whole-file retry)
///   /norange-truncated/{size} ignores Range, first answer ends cleanly before Content-Length
///   /norange-unknown/{size}   ignores Range, chunked response without Content-Length
///   /slow/{size}              range support, waits a moment before answering (for shared downloads)
///   /broken/{size}            the first answer per file breaks off half-way (for resuming)
///   /missing                  404
/// </summary>
public sealed class FakeCdn : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, int> _broken = new();

    public ConcurrentDictionary<string, int> Requests { get; } = new();
    public ConcurrentQueue<string> Ranges { get; } = new();
    public ConcurrentQueue<string?> LoopHeaders { get; } = new();
    public ConcurrentQueue<string> Signatures { get; } = new();
    public Action<string>? OnRequest { get; set; }
    /// <summary>Optional hook for custom upstream scenarios; return true if handled.</summary>
    public Func<HttpContext, Task<bool>>? CustomHandler { get; set; }
    public int Port { get; }

    public static byte At(long i) => (byte)((i * 31 + 7) % 251);

    public static byte[] Content(long from, long count)
    {
        var b = new byte[count];
        for (long i = 0; i < count; i++) b[i] = At(from + i);
        return b;
    }

    private static async Task WriteContentAsync(Stream dst, long from, long count, CancellationToken ct)
    {
        var buf = new byte[Math.Min(count, 256 * 1024)];
        long written = 0;
        while (written < count)
        {
            var n = (int)Math.Min(buf.Length, count - written);
            for (var i = 0; i < n; i++) buf[i] = At(from + written + i);
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            written += n;
        }
    }

    private FakeCdn(WebApplication app, int port)
    {
        _app = app;
        Port = port;
    }

    public static async Task<FakeCdn> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        FakeCdn? cdn = null;
        app.Run(ctx => cdn!.Handle(ctx));
        await app.StartAsync();
        var port = new Uri(app.Urls.First()).Port;
        cdn = new FakeCdn(app, port);
        return cdn;
    }

    private async Task Handle(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value!;
        Requests.AddOrUpdate(path, 1, (_, n) => n + 1);
        Ranges.Enqueue(ctx.Request.Headers.Range.ToString());
        LoopHeaders.Enqueue(ctx.Request.Headers["X-LanCache-Processed-By"].ToString());
        OnRequest?.Invoke(path);
        if (CustomHandler is not null && await CustomHandler(ctx)) return;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !long.TryParse(parts[1], out var size))
        {
            ctx.Response.StatusCode = 404;
            await ctx.Response.WriteAsync("not here");
            return;
        }
        ctx.Response.ContentType = "application/octet-stream";
        if (parts[0] is "slow" or "norange-slow") await Task.Delay(400);
        // like Ubisoft's CDN: only with a valid signature in the query
        if (parts[0] == "signed")
        {
            Signatures.Enqueue(ctx.Request.Query["sig"].ToString());
            if (ctx.Request.Query["sig"] != "good")
            {
                ctx.Response.StatusCode = 403;
                return;
            }
        }

        if (parts[0] == "norange-unknown")
        {
            // flush a first piece before finishing so Kestrel uses chunked transfer (no Content-Length)
            var first = Math.Min(size, 64 * 1024);
            await WriteContentAsync(ctx.Response.Body, 0, first, ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            if (size > first) await WriteContentAsync(ctx.Response.Body, first, size - first, ctx.RequestAborted);
            return;
        }

        if (parts[0] is "norange-broken" or "norange-truncated")
        {
            ctx.Response.ContentLength = size;
            if (_broken.AddOrUpdate(path, 1, (_, n) => n + 1) == 1)
            {
                // cut past the first 1 MiB slice so the multi-slice writer has already closed slice 0 and is mid-slice 1
                var cut = size > Gamestash.Proxy.CacheStore.SliceSize
                    ? Gamestash.Proxy.CacheStore.SliceSize + Math.Max(1, (size - Gamestash.Proxy.CacheStore.SliceSize) / 2)
                    : size / 2;
                await WriteContentAsync(ctx.Response.Body, 0, cut, ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                if (parts[0] == "norange-broken") ctx.Abort();
                return;
            }
            await WriteContentAsync(ctx.Response.Body, 0, size, ctx.RequestAborted);
            return;
        }

        var range = ctx.Request.Headers.Range.ToString();
        if (parts[0] is "norange" or "norange-slow" || string.IsNullOrEmpty(range))
        {
            ctx.Response.ContentLength = size;
            await WriteContentAsync(ctx.Response.Body, 0, size, ctx.RequestAborted);
            return;
        }
        var spec = range["bytes=".Length..].Split('-');
        var from = long.Parse(spec[0]);
        var to = Math.Min(spec[1].Length > 0 ? long.Parse(spec[1]) : size - 1, size - 1);
        if (from >= size)
        {
            ctx.Response.StatusCode = 416;
            ctx.Response.Headers.ContentRange = $"bytes */{size}";
            return;
        }
        ctx.Response.StatusCode = 206;
        ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{size}";
        ctx.Response.ContentLength = to - from + 1;
        var data = Content(from, to - from + 1);
        if (parts[0] == "broken" && _broken.AddOrUpdate(path, 1, (_, n) => n + 1) == 1)
        {
            await ctx.Response.Body.WriteAsync(data.AsMemory(0, data.Length / 2));
            await ctx.Response.Body.FlushAsync();
            ctx.Abort();
            return;
        }
        await ctx.Response.Body.WriteAsync(data);
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
