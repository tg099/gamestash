using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using Gamestash.Proxy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests;

/// <summary>Gamestash with its cache pointed at a fake CDN.</summary>
public sealed class ProxyApp : WebApplicationFactory<Program>
{
    public const int CachePort = 9080;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
    private readonly int _cdnPort;
    private readonly string? _maxGb;

    public ProxyApp(int cdnPort, string? maxGb = null)
    {
        _cdnPort = cdnPort;
        _maxGb = maxGb;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("GAMESTASH_DATA_DIR", Path.Combine(_dir, "data"));
        builder.UseSetting("GAMESTASH_CACHE_DIR", Path.Combine(_dir, "cache"));
        builder.UseSetting("GAMESTASH_WEB_DIR", Path.Combine(_dir, "no-web"));
        builder.UseSetting("GAMESTASH_UPDATE_CHECK", "false");
        builder.UseSetting("GAMESTASH_CACHE_PORT", CachePort.ToString());
        builder.UseSetting("GAMESTASH_HTTPS_PORT", "0");
        if (_maxGb is not null) builder.UseSetting("GAMESTASH_CACHE_MAX_GB", _maxGb);
        builder.ConfigureTestServices(s => s.AddSingleton<IUpstreamResolver>(new ToCdn(_cdnPort)));
    }

    private sealed class ToCdn(int port) : IUpstreamResolver
    {
        public Task<IPEndPoint> ResolveAsync(string host, int _, CancellationToken ct) => Task.FromResult(new IPEndPoint(IPAddress.Loopback, port));
    }

    public sealed record Reply(int Status, IHeaderDictionary Headers, byte[] Body);

    /// <summary>A request as a PC sends it to the cache port.</summary>
    public async Task<Reply> Get(string host, string path, string? range = null, string? agent = null, string method = "GET", string? loop = null)
    {
        var ctx = await Server.SendAsync(c =>
        {
            c.Connection.LocalPort = CachePort;
            c.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.23");
            c.Request.Method = method;
            c.Request.Scheme = "http";
            c.Request.Host = new HostString(host);
            c.Request.Path = path;
            if (range is not null) c.Request.Headers.Range = range;
            if (agent is not null) c.Request.Headers.UserAgent = agent;
            if (loop is not null) c.Request.Headers["X-LanCache-Processed-By"] = loop;
        });
        using var ms = new MemoryStream();
        await ctx.Response.Body.CopyToAsync(ms);
        return new Reply(ctx.Response.StatusCode, ctx.Response.Headers, ms.ToArray());
    }

    public T Service<T>() where T : notnull => Services.GetRequiredService<T>();

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}

public sealed class ProxyTests : IAsyncLifetime
{
    private const string Blizzard = "level3.blizzard.com";
    private const string SteamAgent = "Valve/Steam HTTP Client 1.0";
    private FakeCdn _cdn = null!;
    private ProxyApp _app = null!;

    public async Task InitializeAsync()
    {
        SliceFetcher.Stall = TimeSpan.FromSeconds(2);
        _cdn = await FakeCdn.StartAsync();
        _app = new ProxyApp(_cdn.Port);
    }

    public async Task DisposeAsync()
    {
        _app.Dispose();
        await _cdn.DisposeAsync();
    }

    [Fact]
    public async Task A_file_is_downloaded_once_then_served_from_the_cache()
    {
        const int size = 2_600_000; // three slices
        var first = await _app.Get(Blizzard, $"/file/{size}");
        Assert.Equal(200, first.Status);
        Assert.Equal(FakeCdn.Content(0, size), first.Body);
        Assert.Equal(3, _cdn.Requests[$"/file/{size}"]);
        Assert.Equal("bytes", first.Headers.AcceptRanges.ToString());

        var second = await _app.Get(Blizzard, $"/file/{size}");
        Assert.Equal(FakeCdn.Content(0, size), second.Body);
        Assert.Equal(3, _cdn.Requests[$"/file/{size}"]);
        Assert.Equal(size, _app.Service<CacheStore>().UsedBytes);
    }

    [Fact]
    public async Task Ranges_across_slices_are_answered_exactly()
    {
        const int size = 3_000_000;
        var r = await _app.Get(Blizzard, $"/file/{size}", "bytes=1048000-1049999");
        Assert.Equal(206, r.Status);
        Assert.Equal($"bytes 1048000-1049999/{size}", r.Headers.ContentRange.ToString());
        Assert.Equal(FakeCdn.Content(1_048_000, 2000), r.Body);

        var tail = await _app.Get(Blizzard, $"/file/{size}", "bytes=-100");
        Assert.Equal(FakeCdn.Content(size - 100, 100), tail.Body);

        var beyond = await _app.Get(Blizzard, $"/file/{size}", $"bytes={size}-");
        Assert.Equal(416, beyond.Status);
    }

    [Fact]
    public async Task Several_ranges_are_answered_in_parts_like_a_cdn()
    {
        // Riot's patcher asks for several pieces of a bundle at once and wants 206 with one part per range
        const int size = 3_000_000;
        foreach (var round in new[] { "miss", "hit" })
        {
            var r = await _app.Get("lol.dyn.riotcdn.net", $"/file/{size}", "bytes=1048000-1049999,10-19,15-24,2999990-");
            Assert.Equal(206, r.Status);
            var type = r.Headers.ContentType.ToString();
            Assert.StartsWith("multipart/byteranges; boundary=", type);
            Assert.Equal(r.Body.Length, r.Headers.ContentLength);
            var parts = ReadParts(r.Body, type["multipart/byteranges; boundary=".Length..]);
            Assert.Equal(["bytes 10-24/3000000", "bytes 1048000-1049999/3000000", "bytes 2999990-2999999/3000000"], parts.Select(p => p.Range));
            Assert.Equal(FakeCdn.Content(10, 15), parts[0].Body);
            Assert.Equal(FakeCdn.Content(1_048_000, 2000), parts[1].Body);
            Assert.Equal(FakeCdn.Content(2_999_990, 10), parts[2].Body);
        }

        // ranges that touch become one: a plain 206
        var one = await _app.Get("lol.dyn.riotcdn.net", $"/file/{size}", "bytes=0-9,10-19");
        Assert.Equal(206, one.Status);
        Assert.Equal($"bytes 0-19/{size}", one.Headers.ContentRange.ToString());
        Assert.Equal(FakeCdn.Content(0, 20), one.Body);
    }

    private static List<(string Range, byte[] Body)> ReadParts(byte[] body, string boundary)
    {
        var text = System.Text.Encoding.Latin1.GetString(body);
        Assert.EndsWith($"\r\n--{boundary}--\r\n", text);
        var parts = new List<(string, byte[])>();
        foreach (var chunk in text[..text.LastIndexOf($"\r\n--{boundary}--", StringComparison.Ordinal)].Split($"--{boundary}\r\n").Skip(1))
        {
            var part = chunk.EndsWith("\r\n", StringComparison.Ordinal) ? chunk[..^2] : chunk;
            var split = part.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var range = part[..split].Split("\r\n").Single(h => h.StartsWith("Content-Range: ", StringComparison.Ordinal))["Content-Range: ".Length..];
            parts.Add((range, System.Text.Encoding.Latin1.GetBytes(part[(split + 4)..])));
        }
        return parts;
    }

    [Fact]
    public async Task Upstream_is_always_asked_in_whole_slices_with_the_loop_header()
    {
        await _app.Get(Blizzard, "/file/1500000", "bytes=10-20");
        Assert.Contains("bytes=0-1048575", _cdn.Ranges);
        Assert.All(_cdn.LoopHeaders, h => Assert.Equal("gamestash", h));
    }

    [Fact]
    public async Task Concurrent_requests_share_one_download()
    {
        var all = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => _app.Get(Blizzard, "/slow/700000")));
        Assert.All(all, r => Assert.Equal(FakeCdn.Content(0, 700_000), r.Body));
        Assert.Equal(1, _cdn.Requests["/slow/700000"]);
    }

    [Fact]
    public async Task A_broken_connection_is_resumed_where_it_stopped()
    {
        const int size = 1_500_000;
        var r = await _app.Get(Blizzard, $"/broken/{size}");
        Assert.Equal(FakeCdn.Content(0, size), r.Body);
        // the retry asked only for what was missing: from somewhere inside the first slice, not from its start
        // (how much of the broken answer arrived before the cut depends on timing)
        Assert.Contains(_cdn.Ranges, x => long.Parse(x["bytes=".Length..x.IndexOf('-')]) is > 0 and < Gamestash.Proxy.CacheStore.SliceSize);
    }

    [Fact]
    public async Task Servers_without_ranges_still_work()
    {
        var small = await _app.Get(Blizzard, "/norange/400000");
        Assert.Equal(FakeCdn.Content(0, 400_000), small.Body);
        await _app.Get(Blizzard, "/norange/400000");
        Assert.Equal(1, _cdn.Requests["/norange/400000"]); // fits one slice: cached

        var big = await _app.Get(Blizzard, "/norange/2000000");
        Assert.Equal(200, big.Status);
        Assert.Equal(FakeCdn.Content(0, 2_000_000), big.Body);
        var again = await _app.Get(Blizzard, "/norange/2000000");
        Assert.Equal(200, again.Status);
        Assert.Equal(FakeCdn.Content(0, 2_000_000), again.Body);
        Assert.Equal(1, _cdn.Requests["/norange/2000000"]); // split into slices and cached
        Assert.Equal(2_400_000, _app.Service<CacheStore>().UsedBytes);

        // missing slice 1 on a no-range server recovers cleanly instead of returning 416
        foreach (var f in Directory.EnumerateFiles(_app.Service<CacheStore>().Root, "*.1", SearchOption.AllDirectories)) File.Delete(f);
        var recovered = await _app.Get(Blizzard, "/norange/2000000");
        Assert.Equal(200, recovered.Status);
        Assert.Equal(FakeCdn.Content(0, 2_000_000), recovered.Body);
        Assert.Equal(2, _cdn.Requests["/norange/2000000"]);
        await _app.Get(Blizzard, "/norange/2000000");
        Assert.Equal(2, _cdn.Requests["/norange/2000000"]);
    }

    [Theory]
    [InlineData(1_061_168)]
    [InlineData(1_048_864)]
    public async Task Steam_chunks_slightly_over_1_MiB_without_ranges_are_cached_and_counted_accurately(int size)
    {
        var path = $"/norange/{size}";
        var traffic = _app.Service<Traffic>();
        var store = _app.Service<CacheStore>();

        // cold download: 1 upstream request, all bytes counted as Miss (not Hit for slice 1)
        var first = await _app.Get("cache3-fra1.steamcontent.com", path, agent: SteamAgent);
        Assert.Equal(200, first.Status);
        Assert.Equal(FakeCdn.Content(0, size), first.Body);
        Assert.Equal(1, _cdn.Requests[path]);
        Assert.Equal(size, store.UsedBytes);
        Assert.Equal((0L, (long)size), traffic.Totals());

        // warm hit from another Steam CDN host: 0 extra CDN requests, all bytes counted as Hit
        var second = await _app.Get("cache9-ams1.steamcontent.com", path, agent: SteamAgent);
        Assert.Equal(200, second.Status);
        Assert.Equal(FakeCdn.Content(0, size), second.Body);
        Assert.Equal(1, _cdn.Requests[path]);
        Assert.Equal(((long)size, (long)size), traffic.Totals());

        // range across the 1 MiB slice boundary served straight from cache
        var part = await _app.Get("cache9-ams1.steamcontent.com", path, range: "bytes=1048000-1048863", agent: SteamAgent);
        Assert.Equal(206, part.Status);
        Assert.Equal($"bytes 1048000-1048863/{size}", part.Headers.ContentRange.ToString());
        Assert.Equal(FakeCdn.Content(1_048_000, 864), part.Body);
        Assert.Equal(1, _cdn.Requests[path]);
    }

    [Theory]
    [InlineData("norange-broken")]
    [InlineData("norange-truncated")]
    public async Task Broken_or_truncated_multi_slice_no_range_responses_retry_cleanly_without_leaking_temps(string mode)
    {
        const int size = 1_500_000;
        var path = $"/{mode}/{size}";
        var store = _app.Service<CacheStore>();

        var first = await _app.Get(Blizzard, path);
        Assert.Equal(200, first.Status);
        Assert.Equal(FakeCdn.Content(0, size), first.Body);
        Assert.Equal(2, _cdn.Requests[path]);
        Assert.Equal(size, store.UsedBytes);
        Assert.Empty(Directory.EnumerateFiles(store.TempDir));

        var second = await _app.Get(Blizzard, path);
        Assert.Equal(200, second.Status);
        Assert.Equal(FakeCdn.Content(0, size), second.Body);
        Assert.Equal(2, _cdn.Requests[path]);
    }

    [Fact]
    public async Task Concurrent_requests_for_a_multi_slice_no_range_file_share_one_download()
    {
        const int size = 1_500_000;
        var all = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => _app.Get(Blizzard, $"/norange-slow/{size}")));
        Assert.All(all, r =>
        {
            Assert.Equal(200, r.Status);
            Assert.Equal(FakeCdn.Content(0, size), r.Body);
        });
        Assert.Equal(1, _cdn.Requests[$"/norange-slow/{size}"]);
        Assert.Equal(size, _app.Service<CacheStore>().UsedBytes);
    }

    [Fact]
    public async Task Oversized_and_unknown_length_no_range_files_pass_through_uncached()
    {
        var store = _app.Service<CacheStore>();
        var fetcher = _app.Service<SliceFetcher>();

        const int oversized = 17_000_000; // > SliceFetcher.MaxWholeFile (16 MiB)
        var bigPath = $"/norange/{oversized}";
        var bigKey = new ObjectKey("blizzard", bigPath, "blizzard", Blizzard);
        var big = await _app.Get(Blizzard, bigPath);
        Assert.Equal(200, big.Status);
        Assert.Equal(FakeCdn.Content(0, oversized), big.Body);
        Assert.True(fetcher.KnownUncacheable(bigKey));
        Assert.Equal(0, store.UsedBytes);
        var bigReqsAfterFirst = _cdn.Requests[bigPath];
        var bigAgain = await _app.Get(Blizzard, bigPath);
        Assert.Equal(200, bigAgain.Status);
        Assert.Equal(FakeCdn.Content(0, oversized), bigAgain.Body);
        // known uncacheable: goes straight to passthrough (1 extra CDN request, not 2)
        Assert.Equal(bigReqsAfterFirst + 1, _cdn.Requests[bigPath]);

        const int unknownSize = 1_500_000;
        var unknownPath = $"/norange-unknown/{unknownSize}";
        var unknownKey = new ObjectKey("blizzard", unknownPath, "blizzard", Blizzard);
        var unknown = await _app.Get(Blizzard, unknownPath);
        Assert.Equal(200, unknown.Status);
        Assert.Equal(FakeCdn.Content(0, unknownSize), unknown.Body);
        Assert.True(fetcher.KnownUncacheable(unknownKey));
        Assert.Equal(0, store.UsedBytes);
    }

    [Fact]
    public async Task Errors_are_passed_on_and_not_cached()
    {
        var r = await _app.Get(Blizzard, "/missing");
        Assert.Equal(404, r.Status);
        await _app.Get(Blizzard, "/missing");
        Assert.Equal(2, _cdn.Requests["/missing"]);
    }

    [Fact]
    public async Task Unknown_hosts_are_passed_through_uncached()
    {
        var r = await _app.Get("downloads.example.org", "/file/5000");
        Assert.Equal(FakeCdn.Content(0, 5000), r.Body);
        await _app.Get("downloads.example.org", "/file/5000");
        Assert.Equal(2, _cdn.Requests["/file/5000"]);
        Assert.Equal(0, _app.Service<CacheStore>().UsedBytes);
    }

    [Fact]
    public async Task Steam_is_recognised_by_its_user_agent_whatever_the_host()
    {
        await _app.Get("cache3-fra1.steamcontent.com", "/file/200000", agent: SteamAgent);
        // another Steam server, same path: the same cache entry (key "steam" + path, like LanCache)
        var r = await _app.Get("cache9-ams1.steamcontent.com", "/file/200000", agent: SteamAgent);
        Assert.Equal(FakeCdn.Content(0, 200_000), r.Body);
        Assert.Equal(1, _cdn.Requests["/file/200000"]);
    }

    [Fact]
    public async Task Loops_are_refused_and_the_heartbeat_answers()
    {
        Assert.Equal(508, (await _app.Get(Blizzard, "/file/10", loop: "gamestash")).Status);
        var hb = await _app.Get("lancache.steamcontent.com", "/lancache-heartbeat");
        Assert.Equal(204, hb.Status);
        Assert.Equal("gamestash", hb.Headers["X-LanCache-Processed-By"].ToString());
    }

    [Fact]
    public async Task The_heartbeat_fails_when_the_cache_folder_is_gone()
    {
        var root = _app.Service<CacheStore>().Root;
        Assert.Equal(204, (await _app.Get("x", "/lancache-heartbeat")).Status);
        Directory.Move(root, root + ".gone");
        try
        {
            Assert.Equal(503, (await _app.Get("x", "/lancache-heartbeat")).Status);
        }
        finally
        {
            Directory.Move(root + ".gone", root);
        }
    }

    [Fact]
    public async Task Head_answers_from_the_cache()
    {
        await _app.Get(Blizzard, "/file/300000");
        var head = await _app.Get(Blizzard, "/file/300000", method: "HEAD");
        Assert.Equal(200, head.Status);
        Assert.Empty(head.Body);
        Assert.Equal("300000", head.Headers.ContentLength.ToString());
        Assert.Equal(1, _cdn.Requests["/file/300000"]);
    }

    [Fact]
    public async Task Version_files_are_never_cached()
    {
        await _app.Get(Blizzard, "/file/100.version");
        await _app.Get(Blizzard, "/file/100.version");
        Assert.Equal(2, _cdn.Requests["/file/100.version"]);
    }

    [Fact]
    public async Task A_vanished_file_is_downloaded_again()
    {
        await _app.Get(Blizzard, "/file/300000");
        foreach (var f in Directory.EnumerateFiles(_app.Service<CacheStore>().Root, "*.0", SearchOption.AllDirectories)) File.Delete(f);
        var r = await _app.Get(Blizzard, "/file/300000");
        Assert.Equal(FakeCdn.Content(0, 300_000), r.Body);
        Assert.Equal(2, _cdn.Requests["/file/300000"]);
    }

    [Fact]
    public async Task The_summary_counts_what_came_from_where()
    {
        await _app.Get(Blizzard, "/file/400000");
        await _app.Get(Blizzard, "/file/400000");
        var web = _app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        web.DefaultRequestHeaders.Add("X-Gamestash", "1");
        (await web.PostAsJsonAsync("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).EnsureSuccessStatusCode();
        var s = JsonDocument.Parse(await web.GetStringAsync("/api/cache/summary")).RootElement;
        Assert.Equal(400_000, s.GetProperty("used_bytes").GetInt64());
        Assert.Equal(400_000, s.GetProperty("today").GetProperty("hit").GetInt64());
        Assert.Equal(400_000, s.GetProperty("today").GetProperty("miss").GetInt64());
        Assert.True(s.GetProperty("traffic_seen").GetBoolean());
        var svc = s.GetProperty("services")[0];
        Assert.Equal("blizzard", svc.GetProperty("service").GetString());
    }

    [Fact]
    public async Task Trailing_dot_in_host_normalizes_cache_key_and_group()
    {
        var first = await _app.Get("lol.dyn.riotcdn.net.", "/file/150000");
        Assert.Equal(200, first.Status);
        Assert.Equal(FakeCdn.Content(0, 150_000), first.Body);

        var meta = _app.Service<CacheStore>().Find("riot", "/file/150000");
        Assert.NotNull(meta);
        using var c = _app.Service<Gamestash.Data.Db>().Open();
        var row = Dapper.SqlMapper.QuerySingle<(string Host, string Group)>(
            c, "SELECT host AS Host, grp AS \"Group\" FROM cache_objects WHERE id = @Id", new { meta!.Id });
        Assert.Equal("lol.dyn.riotcdn.net", row.Host);
        Assert.Equal("lol.dyn.riotcdn.net", row.Group);

        var second = await _app.Get("lol.dyn.riotcdn.net", "/file/150000");
        Assert.Equal(200, second.Status);
        Assert.Equal(1, _cdn.Requests["/file/150000"]);
    }

    [Fact]
    public void Embedded_cache_domains_cover_recent_blizzard_epic_and_riot_pbe_hosts()
    {
        var domains = _app.Service<CacheDomains>();
        Assert.Equal("blizzard", domains.ServiceOf("blzddistkr1-a.akamaihd.net"));
        Assert.Equal("epicgames", domains.ServiceOf("cloudflare.epicgamescdn.com"));
        Assert.Equal("epicgames", domains.ServiceOf("fastly.epicgamescdn.com"));
        Assert.Equal("riot", domains.ServiceOf("pbe.riotcdn.net"));
        Assert.Equal("riot", domains.ServiceOf("lol.pbe.riotcdn.net"));
    }
}

public sealed class EvictionTests : IAsyncLifetime
{
    private FakeCdn _cdn = null!;
    private ProxyApp _app = null!;

    public async Task InitializeAsync()
    {
        _cdn = await FakeCdn.StartAsync();
        _app = new ProxyApp(_cdn.Port, maxGb: "0.0025"); // 2.5 MB
        // a roomy disk, whatever the machine running the tests has left: only the set limit counts
        _app.Service<CacheStore>().DiskInfo = () => (1L << 40, 1L << 39);
    }

    public async Task DisposeAsync()
    {
        _app.Dispose();
        await _cdn.DisposeAsync();
    }

    [Fact]
    public async Task The_least_recently_used_files_make_room()
    {
        for (var i = 1; i <= 4; i++) await _app.Get("level3.blizzard.com", $"/file/{1_000_000 + i}");
        var store = _app.Service<CacheStore>();
        Assert.True(store.UsedBytes > 2_500_000);
        store.MakeRoom();
        Assert.True(store.UsedBytes <= 2_500_000 * 0.97, $"{store.UsedBytes}");
        // the newest one is still there
        await _app.Get("level3.blizzard.com", "/file/1000004");
        Assert.Equal(1, _cdn.Requests["/file/1000004"]);
    }
}

public sealed class StorageFailureTests : IAsyncLifetime
{
    private const string Blizzard = "level3.blizzard.com";
    private FakeCdn _cdn = null!;
    private ProxyApp _app = null!;

    public async Task InitializeAsync()
    {
        _cdn = await FakeCdn.StartAsync();
        _app = new ProxyApp(_cdn.Port);
    }

    public async Task DisposeAsync()
    {
        _app.Dispose();
        await _cdn.DisposeAsync();
    }

    [Fact]
    public async Task Pcs_get_their_download_past_the_cache_when_it_cannot_store()
    {
        var store = _app.Service<CacheStore>();
        // the cache disk went away: nothing can be stored, downloads must still work
        Directory.Delete(store.Root, recursive: true);
        const int size = 2_500_000;
        var whole = await _app.Get(Blizzard, $"/file/{size}");
        Assert.Equal(200, whole.Status);
        Assert.Equal(FakeCdn.Content(0, size), whole.Body);
        Assert.NotNull(store.WriteProblem);
        Assert.Equal(0, store.UsedBytes);

        // a range is passed on as asked, and answered as the server answers it
        var part = await _app.Get(Blizzard, $"/file/{size}", range: "bytes=1048576-1048675");
        Assert.Equal(206, part.Status);
        Assert.Equal(FakeCdn.Content(1048576, 100), part.Body);

        // the health check says what is wrong
        var health = await (await _app.CreateClient().GetAsync("/api/health")).Json(HttpStatusCode.ServiceUnavailable);
        Assert.Equal("missing", health.GetProperty("checks").GetProperty("cache_dir").GetString());
    }

    [Fact]
    public async Task A_removed_temp_folder_is_made_again()
    {
        var store = _app.Service<CacheStore>();
        Directory.Delete(store.TempDir, recursive: true);
        var r = await _app.Get(Blizzard, "/file/500000");
        Assert.Equal(200, r.Status);
        Assert.Equal(500_000, store.UsedBytes);
        Assert.Null(store.WriteProblem);
        Assert.Equal(1, _cdn.Requests["/file/500000"]);
    }

    [Fact]
    public async Task Multi_slice_no_range_passes_through_when_disk_fails_mid_download()
    {
        var store = _app.Service<CacheStore>();
        const int size = 1_500_000;
        var path = $"/norange/{size}";
        var deleted = 0;
        // delete cache root when upstream is contacted, so OpenTemp(temp) passes and DownloadWholeAsync hits CacheWriteException
        _cdn.OnRequest = p =>
        {
            if (p == path && Interlocked.Exchange(ref deleted, 1) == 0 && Directory.Exists(store.Root))
                Directory.Delete(store.Root, recursive: true);
        };

        var r = await _app.Get(Blizzard, path);
        Assert.Equal(200, r.Status);
        Assert.Equal(FakeCdn.Content(0, size), r.Body);
        Assert.NotNull(store.WriteProblem);
        Assert.Equal(0, store.UsedBytes);
    }
}

public sealed class SniTests
{
    [Fact]
    public async Task The_server_name_is_read_from_a_real_client_hello()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var server = await listener.AcceptTcpClientAsync();
        var ssl = new SslStream(client.GetStream());
        _ = ssl.AuthenticateAsClientAsync("cdn1.epicgames.com").ContinueWith(_ => { });

        var buffer = new byte[16 * 1024];
        var length = 0;
        string? host = null;
        while (host is null)
        {
            length += await server.GetStream().ReadAsync(buffer.AsMemory(length));
            var r = SniProxy.TryReadServerName(buffer.AsSpan(0, length), out host);
            Assert.NotEqual(SniProxy.HelloParse.Invalid, r);
        }
        Assert.Equal("cdn1.epicgames.com", host);
    }

    [Fact]
    public void Garbage_is_not_mistaken_for_tls() =>
        Assert.Equal(SniProxy.HelloParse.Invalid, SniProxy.TryReadServerName("GET / HTTP/1.1\r\n"u8, out _));
}
