using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Gamestash.Data;
using Gamestash.Health;
using Gamestash.Manage;
using Gamestash.Metrics;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests;

/// <summary>Gamestash with the cache pointed at a fake CDN and /metrics configured as given.</summary>
public sealed class MetricsApp(int cdnPort, string? metrics, string? token) : WebApplicationFactory<Program>
{
    public const int CachePort = 9080;
    public readonly string Dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("GAMESTASH_DATA_DIR", Path.Combine(Dir, "data"));
        builder.UseSetting("GAMESTASH_CACHE_DIR", Path.Combine(Dir, "cache"));
        builder.UseSetting("GAMESTASH_WEB_DIR", Path.Combine(Dir, "no-web"));
        builder.UseSetting("GAMESTASH_UPDATE_CHECK", "false");
        builder.UseSetting("GAMESTASH_CACHE_PORT", CachePort.ToString());
        builder.UseSetting("GAMESTASH_HTTPS_PORT", "0");
        builder.UseSetting("GAMESTASH_VERSION", "1.2.3");
        if (metrics is not null) builder.UseSetting("GAMESTASH_METRICS", metrics);
        if (token is not null) builder.UseSetting("GAMESTASH_METRICS_TOKEN", token);
        builder.ConfigureTestServices(s => s.AddSingleton<IUpstreamResolver>(new ToCdn(cdnPort)));
    }

    private sealed class ToCdn(int port) : IUpstreamResolver
    {
        public Task<IPEndPoint> ResolveAsync(string host, int _, CancellationToken ct) => Task.FromResult(new IPEndPoint(IPAddress.Loopback, port));
    }

    /// <summary>A download as a PC asks the cache port for it.</summary>
    public async Task<int> Download(string host, string path)
    {
        var ctx = await Server.SendAsync(c =>
        {
            c.Connection.LocalPort = CachePort;
            c.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.23");
            c.Request.Method = "GET";
            c.Request.Scheme = "http";
            c.Request.Host = new HostString(host);
            c.Request.Path = path;
        });
        await ctx.Response.Body.CopyToAsync(Stream.Null);
        return ctx.Response.StatusCode;
    }

    public T Service<T>() where T : notnull => Services.GetRequiredService<T>();

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
    }
}

public sealed partial class MetricsTests : IAsyncLifetime
{
    private const string Blizzard = "level3.blizzard.com";
    private FakeCdn _cdn = null!;
    private readonly List<MetricsApp> _apps = [];

    public async Task InitializeAsync() => _cdn = await FakeCdn.StartAsync();

    public async Task DisposeAsync()
    {
        foreach (var a in _apps) a.Dispose();
        await _cdn.DisposeAsync();
    }

    private MetricsApp App(string? metrics = "true", string? token = null)
    {
        var app = new MetricsApp(_cdn.Port, metrics, token);
        _apps.Add(app);
        return app;
    }

    [GeneratedRegex("""^([a-zA-Z_:][a-zA-Z0-9_:]*)(\{(?:[a-zA-Z_][a-zA-Z0-9_]*="(?:[^"\\\n]|\\.)*",?)*\})? (\S+)$""")]
    private static partial Regex SampleLine();

    /// <summary>Checks the text format line by line and returns the samples as "name{labels}" → value.</summary>
    private static Dictionary<string, double> Parse(string text)
    {
        Assert.EndsWith("\n", text);
        var samples = new Dictionary<string, double>();
        var help = new HashSet<string>();
        var types = new Dictionary<string, string>();
        string? family = null;
        foreach (var line in text.TrimEnd('\n').Split('\n'))
        {
            if (line.StartsWith("# HELP ", StringComparison.Ordinal))
            {
                var name = line.Split(' ')[2];
                Assert.True(help.Add(name), $"HELP twice for {name}");
                family = name;
                continue;
            }
            if (line.StartsWith("# TYPE ", StringComparison.Ordinal))
            {
                var parts = line.Split(' ');
                Assert.Equal(family, parts[2]);
                Assert.Contains(parts[3], new[] { "gauge", "counter" });
                types[parts[2]] = parts[3];
                continue;
            }
            var m = SampleLine().Match(line);
            Assert.True(m.Success, $"not a sample line: {line}");
            var metric = m.Groups[1].Value;
            // samples follow their own family's header directly
            Assert.Equal(family, metric);
            Assert.StartsWith("gamestash_", metric);
            if (types[metric] == "counter") Assert.EndsWith("_total", metric);
            var value = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            Assert.True(samples.TryAdd(metric + m.Groups[2].Value, value), $"sample twice: {line}");
        }
        return samples;
    }

    private static async Task<Dictionary<string, double>> Scrape(HttpClient c)
    {
        var res = await c.GetAsync("/metrics");
        var body = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == HttpStatusCode.OK, body);
        Assert.Equal("text/plain; version=0.0.4; charset=utf-8", res.Content.Headers.ContentType?.ToString());
        return Parse(body);
    }

    [Fact]
    public async Task Metrics_are_off_unless_switched_on()
    {
        var app = App(metrics: null);
        var res = await app.CreateClient().GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        // not the web UI's index.html, but a hint what to set
        Assert.Contains("GAMESTASH_METRICS=true", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_token_is_required_when_one_is_set()
    {
        var c = App(token: "s3cret-token").CreateClient();
        var none = await c.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal("Bearer", none.Headers.WwwAuthenticate.First().Scheme);

        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/metrics")).StatusCode);

        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "s3cret-token");
        var m = await Scrape(c);
        Assert.Equal(1, m["gamestash_build_info{version=\"1.2.3\"}"]);
    }

    [Fact]
    public async Task Without_a_token_anyone_on_the_network_may_scrape()
    {
        var m = await Scrape(App().CreateClient());
        Assert.Equal(0, m["gamestash_cache_used_bytes"]);
        Assert.Equal(0, m["gamestash_game_mode"]);
        Assert.Equal(1, m["gamestash_prefill_status{status=\"idle\"}"]);
        Assert.Equal(0, m["gamestash_prefill_jobs{state=\"waiting\"}"]);
        Assert.Equal(0, m["gamestash_steam_accounts{state=\"connected\"}"]);
        Assert.Equal(0, m["gamestash_epic_accounts{state=\"sign_in_again\"}"]);
        Assert.Equal(0, m["gamestash_homeassistant_connected"]);
        Assert.True(m["gamestash_disk_size_bytes"] > 0);
        Assert.True(m["gamestash_start_time_seconds"] > 1_700_000_000);
        // no checks ran yet: their metrics are left out rather than reported as 0 problems
        Assert.DoesNotContain(m.Keys, k => k.StartsWith("gamestash_integrity_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Numbers_come_from_the_cache_traffic_and_game_mode()
    {
        var app = App();
        const int size = 2_600_000; // three slices
        Assert.Equal(200, await app.Download(Blizzard, $"/file/{size}"));
        Assert.Equal(200, await app.Download(Blizzard, $"/file/{size}"));
        var service = app.Service<CacheDomains>().ServiceOf(Blizzard)!;
        app.Service<GameMode>().Set("user:1", "Sam", true, "Elden Ring", null);
        app.Service<Settings>().Set(IntegrityCheck.ReportKey, new IntegrityReport(1000, 2, 2_000_000, 1, 500, 3, 300, 4, 400, false, 1_780_000_000));

        var c = app.CreateClient();
        var m = await Scrape(c);
        Assert.Equal(size, m["gamestash_cache_used_bytes"]);
        Assert.Equal(size, m[$"gamestash_cache_service_bytes{{service=\"{service}\"}}"]);
        Assert.Equal(1, m[$"gamestash_cache_objects{{service=\"{service}\"}}"]);
        Assert.Equal(3, m[$"gamestash_cache_slices{{service=\"{service}\"}}"]);
        Assert.Equal(size, m[$"gamestash_served_bytes_total{{service=\"{service}\",source=\"internet\"}}"]);
        Assert.Equal(size, m[$"gamestash_served_bytes_total{{service=\"{service}\",source=\"cache\"}}"]);
        Assert.Equal(1, m["gamestash_game_mode"]);
        Assert.Equal(1, m["gamestash_game_mode_sources"]);
        Assert.Equal(1_780_000_000, m["gamestash_integrity_last_run_timestamp_seconds"]);
        Assert.Equal(2, m["gamestash_integrity_problems{kind=\"missing\"}"]);
        Assert.Equal(3, m["gamestash_integrity_problems{kind=\"orphan\"}"]);

        // a third download: the counter goes up at once
        await app.Download(Blizzard, $"/file/{size}");
        m = await Scrape(c);
        Assert.Equal(2 * size, m[$"gamestash_served_bytes_total{{service=\"{service}\",source=\"cache\"}}"]);
    }

    [Fact]
    public async Task Health_reports_a_cache_folder_that_went_away()
    {
        var app = App();
        var c = app.CreateClient();
        var ok = await (await c.GetAsync("/api/health")).Json();
        Assert.Equal("ok", ok.GetProperty("status").GetString());
        Assert.Equal("1.2.3", ok.GetProperty("version").GetString());
        Assert.Equal("ok", ok.GetProperty("checks").GetProperty("cache_dir").GetString());
        Assert.Equal("ok", ok.GetProperty("checks").GetProperty("database").GetString());

        // the probe keeps its answer for a few seconds; a fresh one sees the missing folder
        Directory.Delete(Path.Combine(app.Dir, "cache"), recursive: true);
        var probe = new HealthProbe(app.Service<GamestashConfig>(), app.Service<Db>(), TimeProvider.System);
        Assert.Equal("missing", probe.Check().CacheDir);
        Assert.False(probe.Check().Ok);
    }

    [Fact]
    public void Folder_check_names_unwritable_folders()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Equal("ok", HealthProbe.Folder(dir));
            Assert.Empty(Directory.EnumerateFileSystemEntries(dir));
            Assert.Equal("missing", HealthProbe.Folder(Path.Combine(dir, "nope")));
            if (OperatingSystem.IsWindows()) return;
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            // root may write anyway; then there is nothing to see
            if (CanWrite(dir)) return;
            Assert.Equal("not_writable", HealthProbe.Folder(dir));
            var config = new GamestashConfig(Path.Combine(dir, "data"), dir, 8080, "dev", "x/y", false, dir, 0, 80, 443, []);
            Assert.False(HealthFeature.FoldersUsable(config, NullLogger.Instance));
        }
        finally
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(dir, recursive: true);
        }
    }

    private static bool CanWrite(string dir)
    {
        try
        {
            File.WriteAllText(Path.Combine(dir, "x"), "");
            File.Delete(Path.Combine(dir, "x"));
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public void Exposition_escapes_labels_and_keeps_numbers_exact()
    {
        var m = new Exposition();
        m.Gauge("gamestash_x_bytes", "Help with \\ and\nnewline.")
            .Sample(1234567890123, ("a", "quote \" back\\slash\nline"))
            .Sample(0.5)
            .Sample(double.NaN, ("b", ""));
        m.Counter("gamestash_y_total", "Counted.").Sample(true);
        Assert.Equal(
            """
            # HELP gamestash_x_bytes Help with \\ and\nnewline.
            # TYPE gamestash_x_bytes gauge
            gamestash_x_bytes{a="quote \" back\\slash\nline"} 1234567890123
            gamestash_x_bytes 0.5
            gamestash_x_bytes{b=""} NaN
            # HELP gamestash_y_total Counted.
            # TYPE gamestash_y_total counter
            gamestash_y_total 1

            """.Replace("\r\n", "\n"), m.ToString());
        Assert.Throws<InvalidOperationException>(() => m.Gauge("gamestash_x_bytes", "again"));
        Assert.Throws<ArgumentException>(() => m.Counter("gamestash_z", "no _total"));
        Assert.Throws<ArgumentException>(() => m.Gauge("1bad", "name"));
        Assert.Equal("+Inf", Exposition.Format(double.PositiveInfinity));
        Assert.Equal("1.5E+20", Exposition.Format(1.5e20));
    }

    [Theory]
    [InlineData("Bearer abc", true)]
    [InlineData("bearer abc ", true)]
    [InlineData("Bearer abd", false)]
    [InlineData("Basic abc", false)]
    [InlineData("", false)]
    public void Bearer_token_is_compared_exactly(string header, bool ok) => Assert.Equal(ok, MetricsFeature.Authorized(header, "abc"));

    [Fact]
    public async Task Live_client_metrics_exclude_prefill_traffic()
    {
        var app = App();
        var c = app.CreateClient();
        var traffic = app.Service<Traffic>();

        using var prefill = traffic.Begin(PrefillEngine.Client, "steam", "cdn.example", "/depot/1/chunk/a", daily: false);
        prefill.Miss(200_000);
        prefill.Hit(50_000);
        using var pc = traffic.Begin("192.168.1.50", "steam", "cdn.example", "/depot/2/chunk/b");
        pc.Hit(40_000);

        for (var i = 0; i < 60 && traffic.Current.Sessions.Count < 2; i++) await Task.Delay(50);
        Assert.Equal(2, traffic.Current.Sessions.Count);

        var m = await Scrape(c);
        Assert.Equal(1, m["gamestash_active_downloads"]);
        Assert.True(m["gamestash_client_bytes_per_second{source=\"cache\"}"] > 0);
        Assert.Equal(0, m["gamestash_client_bytes_per_second{source=\"internet\"}"]);
    }
}

public sealed class DamageTests
{
    [Fact]
    public async Task A_damaged_domain_list_or_setting_stops_nothing()
    {
        using var app = new AppFactory(new Dictionary<string, string> { ["GAMESTASH_UPSTREAM_DNS"] = "dns.google" });
        Directory.CreateDirectory(app.DataDir);
        // the kept copy of the domain list emptied (a crash, a full disk): the built-in list takes over
        await File.WriteAllTextAsync(Path.Combine(app.DataDir, "cache-domains.json"), "null");
        var c = app.CreateClient();
        Assert.Equal("ok", (await (await c.GetAsync("/api/health")).Json()).GetProperty("status").GetString());
        Assert.Equal("steam", app.Services.GetRequiredService<CacheDomains>().ServiceOf("lancache.steamcontent.com"));
        // an upstream DNS that isn't an address: the defaults instead of a cache that can't start
        Assert.Equal(GamestashConfig.DefaultDns, app.Services.GetRequiredService<GamestashConfig>().UpstreamDns);

        // a setting stored by a version where it had another shape reads as not set
        var settings = app.Services.GetRequiredService<Settings>();
        settings.Set("manage.tidy", "no longer an object");
        Assert.Null(settings.Get<TidySettings>("manage.tidy"));
        Assert.True(app.Services.GetRequiredService<Tidy>().Current.Auto);
    }
}
