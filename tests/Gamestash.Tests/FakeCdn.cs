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
///   /file/{size}      range support (206), like real CDNs
///   /norange/{size}   ignores Range, always the whole file
///   /slow/{size}      range support, waits a moment before answering (for shared downloads)
///   /broken/{size}    the first answer per file breaks off half-way (for resuming)
///   /missing          404
/// </summary>
public sealed class FakeCdn : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, int> _broken = new();

    public ConcurrentDictionary<string, int> Requests { get; } = new();
    public ConcurrentQueue<string> Ranges { get; } = new();
    public ConcurrentQueue<string?> LoopHeaders { get; } = new();
    public ConcurrentQueue<string> Signatures { get; } = new();
    public int Port { get; }

    public static byte At(long i) => (byte)((i * 31 + 7) % 251);

    public static byte[] Content(long from, long count)
    {
        var b = new byte[count];
        for (long i = 0; i < count; i++) b[i] = At(from + i);
        return b;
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
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !long.TryParse(parts[1], out var size))
        {
            ctx.Response.StatusCode = 404;
            await ctx.Response.WriteAsync("not here");
            return;
        }
        ctx.Response.ContentType = "application/octet-stream";
        if (parts[0] == "slow") await Task.Delay(400);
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

        var range = ctx.Request.Headers.Range.ToString();
        if (parts[0] == "norange" || string.IsNullOrEmpty(range))
        {
            ctx.Response.ContentLength = size;
            await ctx.Response.Body.WriteAsync(Content(0, size));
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
