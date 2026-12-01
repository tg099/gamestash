using System.Collections.Concurrent;
using System.Net;
using Gamestash.Notify;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests.Prefill;

/// <summary>Gamestash with its cache pointed at a fake CDN, a steady fake line and recorded notifications.</summary>
public sealed class PrefillApp : WebApplicationFactory<Program>
{
    public const int CachePort = 9080;
    private readonly int _cdnPort;
    private readonly bool _keep;
    private readonly Action<IServiceCollection>? _extra;

    /// <param name="dir">a data folder to reuse (a restart); kept on dispose</param>
    /// <param name="extra">more services for the test (e.g. a fake platform)</param>
    public PrefillApp(int cdnPort, string? dir = null, Action<IServiceCollection>? extra = null)
    {
        _cdnPort = cdnPort;
        _extra = extra;
        _keep = dir is not null;
        Dir = dir ?? Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
    }

    public string Dir { get; }
    public Recorder Notices { get; } = new();
    public FakeProbe Probe { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("GAMESTASH_DATA_DIR", Path.Combine(Dir, "data"));
        builder.UseSetting("GAMESTASH_CACHE_DIR", Path.Combine(Dir, "cache"));
        builder.UseSetting("GAMESTASH_WEB_DIR", Path.Combine(Dir, "no-web"));
        builder.UseSetting("GAMESTASH_UPDATE_CHECK", "false");
        builder.UseSetting("GAMESTASH_CACHE_PORT", CachePort.ToString());
        builder.UseSetting("GAMESTASH_HTTPS_PORT", "0");
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<IUpstreamResolver>(new ToCdn(_cdnPort));
            s.AddSingleton<IRttProbe>(Probe);
            s.AddSingleton<INotifier>(Notices);
            _extra?.Invoke(s);
        });
    }

    public T Service<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>Full speed at any hour, no latency control, PCs don't pause it: runs as fast as the fake CDN.</summary>
    public void Unleash(bool liveFirst = false, string outside = Modes.Full, double? mbit = null) =>
        Service<PrefillSettingsStore>().Save(new PrefillSettings([], outside, mbit, LatencyControl: false, LiveFirst: liveFirst));

    /// <summary>A browser signed in as the first admin.</summary>
    public async Task<HttpClient> Admin()
    {
        var c = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        c.DefaultRequestHeaders.Add("X-Gamestash", "1");
        var setup = await c.Post("/api/auth/setup", new { username = "tristan", display_name = "Tristan", password = "geheim123", setup_code = TestSetup.Code });
        if (setup.StatusCode == HttpStatusCode.Conflict)
            await (await c.Post("/api/auth/login", new { username = "tristan", password = "geheim123" })).Json();
        else
            await setup.Json();
        return c;
    }

    /// <summary>
    /// A host on no platform list, switched to "cache it" as an admin would: its cache key is the host
    /// itself, the same before and after the move to LanCache's platform-name keys.
    /// </summary>
    public async Task CacheUnknown(string host)
    {
        using (var c = Service<Gamestash.Data.Db>().Open())
            Dapper.SqlMapper.Execute(c, "INSERT OR IGNORE INTO unknown_hosts (host, first_seen, last_seen) VALUES (@host, 0, 0)", new { host });
        var admin = await Admin();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Put($"/api/admin/unknown-hosts/{host}", new { cache = true })).StatusCode);
    }

    public async Task<JobRow> WaitFor(long id, Func<JobRow, bool> done, int seconds = 20)
    {
        var store = Service<PrefillStore>();
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var job = store.Get(id)!;
            if (done(job)) return job;
            if (DateTime.UtcNow > until) throw new TimeoutException($"job {id} is {job.State}: {job.ItemsDone}/{job.ItemsTotal}");
            await Task.Delay(100);
        }
    }

    /// <summary>A request as a PC sends it to the cache port.</summary>
    public async Task<(int Status, byte[] Body)> Get(string host, string path, string? agent = null)
    {
        var ctx = await Server.SendAsync(c =>
        {
            c.Connection.LocalPort = CachePort;
            c.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.23");
            c.Request.Method = "GET";
            c.Request.Scheme = "http";
            c.Request.Host = new HostString(host);
            c.Request.Path = path;
            if (agent is not null) c.Request.Headers.UserAgent = agent;
        });
        using var ms = new MemoryStream();
        await ctx.Response.Body.CopyToAsync(ms);
        return (ctx.Response.StatusCode, ms.ToArray());
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!_keep) TryDelete(Dir);
    }

    public static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class ToCdn(int port) : IUpstreamResolver
    {
        public Task<IPEndPoint> ResolveAsync(string host, int _, CancellationToken ct) => Task.FromResult(new IPEndPoint(IPAddress.Loopback, port));
    }

    public sealed class Recorder : INotifier
    {
        public ConcurrentQueue<(NoticeKind Kind, string Title, string Message)> All { get; } = new();
        public void Notify(NoticeKind kind, string title, string message) => All.Enqueue((kind, title, message));
    }

    public sealed class FakeProbe : IRttProbe
    {
        public double? Rtt { get; set; } = 12;
        public Task<double?> MeasureAsync(CancellationToken ct) => Task.FromResult(Rtt);
    }
}
