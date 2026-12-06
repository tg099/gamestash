using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Gamestash.Games;
using Gamestash.Proxy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gamestash.Tests.Manage;

/// <summary>
/// A CDN that serves any path; the size is the number after the last "_" ("/depot/731/chunk/a_300000"),
/// so Steam depots can be filled too. Content is the same deterministic pattern as <see cref="FakeCdn"/>.
/// </summary>
public sealed class AnyCdn : IAsyncDisposable
{
    private readonly WebApplication _app;
    public ConcurrentDictionary<string, int> Requests { get; } = new();
    public int Port { get; }

    private AnyCdn(WebApplication app, int port)
    {
        _app = app;
        Port = port;
    }

    public static async Task<AnyCdn> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        AnyCdn? cdn = null;
        app.Run(ctx => cdn!.Handle(ctx));
        await app.StartAsync();
        cdn = new AnyCdn(app, new Uri(app.Urls.First()).Port);
        return cdn;
    }

    private async Task Handle(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value!;
        Requests.AddOrUpdate(path, 1, (_, n) => n + 1);
        var size = long.Parse(path[(path.LastIndexOf('_') + 1)..]);
        ctx.Response.ContentType = "application/octet-stream";
        var range = ctx.Request.Headers.Range.ToString();
        if (string.IsNullOrEmpty(range))
        {
            ctx.Response.ContentLength = size;
            await ctx.Response.Body.WriteAsync(FakeCdn.Content(0, size));
            return;
        }
        var spec = range["bytes=".Length..].Split('-');
        var from = long.Parse(spec[0]);
        var to = Math.Min(spec[1].Length > 0 ? long.Parse(spec[1]) : size - 1, size - 1);
        ctx.Response.StatusCode = 206;
        ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{size}";
        ctx.Response.ContentLength = to - from + 1;
        await ctx.Response.Body.WriteAsync(FakeCdn.Content(from, to - from + 1));
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

/// <summary>Steam app 730 is made of depots 731 and 732; everything else is unknown.</summary>
public sealed class TestCatalog : IGameCatalog
{
    public GameInfo? ForGroup(string service, string group) =>
        service == "steam" && group is "731" or "732" ? new GameInfo("steam", "730", "Counter-Strike 2", null) : null;

    public IReadOnlyList<string> GroupsOf(string service, string gameId) =>
        service == "steam" && gameId == "730" ? ["731", "732", "733"] : [];
}

/// <summary>Gamestash with the cache pointed at <see cref="AnyCdn"/> and a known game catalog.</summary>
public sealed class ManageApp(int cdnPort, string dir) : WebApplicationFactory<Program>
{
    public const int CachePort = 9080;
    public const string Steam = "Valve/Steam HTTP Client 1.0";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("GAMESTASH_DATA_DIR", Path.Combine(dir, "data"));
        builder.UseSetting("GAMESTASH_CACHE_DIR", Path.Combine(dir, "cache"));
        builder.UseSetting("GAMESTASH_WEB_DIR", Path.Combine(dir, "no-web"));
        builder.UseSetting("GAMESTASH_UPDATE_CHECK", "false");
        builder.UseSetting("GAMESTASH_CACHE_PORT", CachePort.ToString());
        builder.UseSetting("GAMESTASH_HTTPS_PORT", "0");
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<IUpstreamResolver>(new ToCdn(cdnPort));
            s.AddSingleton<IGameCatalog, TestCatalog>();
        });
    }

    private sealed class ToCdn(int port) : IUpstreamResolver
    {
        public Task<IPEndPoint> ResolveAsync(string host, int _, CancellationToken ct) => Task.FromResult(new IPEndPoint(IPAddress.Loopback, port));
    }

    /// <summary>A download as a PC sends it to the cache port; returns the body length.</summary>
    public async Task<int> Get(string host, string path, string? agent = null, string client = "192.168.1.23")
    {
        var ctx = await Server.SendAsync(c =>
        {
            c.Connection.LocalPort = CachePort;
            c.Connection.RemoteIpAddress = IPAddress.Parse(client);
            c.Request.Method = "GET";
            c.Request.Scheme = "http";
            c.Request.Host = new HostString(host);
            c.Request.Path = path;
            if (agent is not null) c.Request.Headers.UserAgent = agent;
        });
        using var ms = new MemoryStream();
        await ctx.Response.Body.CopyToAsync(ms);
        Assert.Equal(200, ctx.Response.StatusCode);
        return (int)ms.Length;
    }

    public T Service<T>() where T : notnull => Services.GetRequiredService<T>();

    public async Task<HttpClient> Admin()
    {
        var c = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        c.DefaultRequestHeaders.Add("X-Gamestash", "1");
        (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).EnsureSuccessStatusCode();
        return c;
    }

    /// <summary>Waits for a background job to finish and returns its final state, which must be <paramref name="expect"/>.</summary>
    public static async Task<JsonElement> Finished(HttpClient c, JsonElement job, string expect = "done")
    {
        var id = job.GetProperty("id").GetInt64();
        for (var i = 0; i < 200; i++)
        {
            var j = await (await c.GetAsync($"/api/manage/jobs/{id}")).Json();
            var state = j.GetProperty("state").GetString();
            if (state is "done" or "failed" or "cancelled")
            {
                Assert.Equal(expect, state);
                return j;
            }
            await Task.Delay(50);
        }
        throw new TimeoutException($"job {id} did not finish");
    }
}
