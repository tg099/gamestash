using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Gamestash.Data;
using Gamestash.Import;
using Gamestash.Proxy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests.Import;

/// <summary>Gamestash with an old LanCache cache mounted and its upstream pointed at a fake CDN.</summary>
public sealed class ImportApp(int cdnPort, string? importDir, string dir) : WebApplicationFactory<Program>
{
    public const int CachePort = 9080;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("GAMESTASH_DATA_DIR", Path.Combine(dir, "data"));
        builder.UseSetting("GAMESTASH_CACHE_DIR", Path.Combine(dir, "cache"));
        builder.UseSetting("GAMESTASH_WEB_DIR", Path.Combine(dir, "no-web"));
        builder.UseSetting("GAMESTASH_UPDATE_CHECK", "false");
        builder.UseSetting("GAMESTASH_CACHE_PORT", CachePort.ToString());
        builder.UseSetting("GAMESTASH_HTTPS_PORT", "0");
        if (importDir is not null) builder.UseSetting("GAMESTASH_IMPORT_DIR", importDir);
        builder.ConfigureTestServices(s => s.AddSingleton<IUpstreamResolver>(new ToCdn(cdnPort)));
    }

    private sealed class ToCdn(int port) : IUpstreamResolver
    {
        public Task<IPEndPoint> ResolveAsync(string host, int _, CancellationToken ct) => Task.FromResult(new IPEndPoint(IPAddress.Loopback, port));
    }

    public async Task<(int Status, IHeaderDictionary Headers, byte[] Body)> Get(string host, string path, string? range = null, string? agent = null, string? rawTarget = null)
    {
        var ctx = await Server.SendAsync(c =>
        {
            c.Connection.LocalPort = CachePort;
            c.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.23");
            c.Request.Method = "GET";
            c.Request.Scheme = "http";
            c.Request.Host = new HostString(host);
            c.Request.Path = path;
            if (rawTarget is not null)
                c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget = rawTarget;
            if (range is not null) c.Request.Headers.Range = range;
            if (agent is not null) c.Request.Headers.UserAgent = agent;
        });
        using var ms = new MemoryStream();
        await ctx.Response.Body.CopyToAsync(ms);
        return (ctx.Response.StatusCode, ctx.Response.Headers, ms.ToArray());
    }

    public T Service<T>() where T : notnull => Services.GetRequiredService<T>();

    public async Task<HttpClient> Admin()
    {
        var web = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        web.DefaultRequestHeaders.Add("X-Gamestash", "1");
        (await web.PostAsJsonAsync("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).EnsureSuccessStatusCode();
        return web;
    }
}

public sealed class ImportTests : IAsyncLifetime
{
    private const string SteamAgent = "Valve/Steam HTTP Client 1.0";
    private const int Slice = NginxFixture.Slice;
    private const string Chunk = "/depot/228990/chunk/7e1b2c3d4e5f60718293a4b5c6d7e8f901234567";
    private const long SteamTotal = 2 * Slice + 5000;      // three slices, all imported
    private const long BlizzTotal = Slice + 300_000;        // two slices, only the first imported
    private const string BlizzPath = "/file/1348576";       // FakeCdn path: the missing slice comes from there

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", "import-" + Guid.NewGuid().ToString("N"));
    private string Lan => Path.Combine(_dir, "lancache");
    private FakeCdn _cdn = null!;
    private ImportApp _app = null!;
    private HttpClient _web = null!;

    public async Task InitializeAsync()
    {
        SliceFetcher.Stall = TimeSpan.FromSeconds(2);
        Directory.CreateDirectory(Lan);
        _cdn = await FakeCdn.StartAsync();
        _app = new ImportApp(_cdn.Port, Lan, _dir);
        _web = await _app.Admin();
    }

    public async Task DisposeAsync()
    {
        _web.Dispose();
        _app.Dispose();
        await _cdn.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>A LanCache folder as found on a real server: Steam (by user agent), Blizzard (by platform name), a host key, junk.</summary>
    private void FillLanCache(bool old = true)
    {
        var cache = Path.Combine(Lan, "cache"); // monolithic keeps its files in /data/cache/cache
        for (var i = 0; i < 3; i++) NginxFixture.WriteSlice(cache, "steam", Chunk, SteamTotal, i, FakeCdn.Content);
        NginxFixture.WriteSlice(cache, "blizzard", BlizzPath, BlizzTotal, 0, FakeCdn.Content);
        // an older LanCache without generated maps: the host is the identity
        NginxFixture.WriteSlice(cache, "eu.cdn.blizzard.com", "/file/700000", 700_000, 0, FakeCdn.Content);
        // what isn't usable
        NginxFixture.WriteSlice(cache, "steam", "/depot/1/chunk/cut", 3 * Slice, 1, FakeCdn.Content, new() { CutBody = 10 });
        var temp = NginxFixture.WriteSlice(cache, "steam", "/depot/1/chunk/tmp", 3 * Slice, 0, FakeCdn.Content);
        File.Move(temp, temp + ".0000000007");
        File.WriteAllText(Path.Combine(Lan, "readme.txt"), "logs are elsewhere");
        if (old)
            foreach (var f in Directory.EnumerateFiles(Lan, "*", SearchOption.AllDirectories))
                File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-3));
    }

    private async Task<JsonElement> Run(string what)
    {
        var res = await _web.PostAsync($"/api/admin/import/{what}", null);
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        await _app.Service<LanCacheImporter>().Idle();
        return await (await _web.GetAsync("/api/admin/import")).Json();
    }

    private static long Skipped(JsonElement report, string reason) =>
        report.GetProperty("skipped").EnumerateArray().Where(x => x.GetProperty("name").GetString() == reason).Sum(x => x.GetProperty("files").GetInt64());

    private int Objects()
    {
        using var c = _app.Service<Db>().Open();
        return c.ExecuteScalar<int>("SELECT COUNT(*) FROM cache_objects");
    }

    [Fact]
    public async Task The_check_counts_everything_and_writes_nothing()
    {
        FillLanCache();
        var s = await Run("check");
        var check = s.GetProperty("check");
        Assert.Equal(8, check.GetProperty("files").GetInt64());
        Assert.Equal(5, check.GetProperty("found").GetInt64());
        Assert.Equal(SteamTotal + Slice + 700_000, check.GetProperty("found_bytes").GetInt64());
        Assert.Equal(1, Skipped(check, "length"));
        Assert.Equal(1, Skipped(check, "temp"));
        Assert.Equal(1, Skipped(check, "foreign"));
        Assert.Equal(0, check.GetProperty("recent").GetInt64());
        var services = check.GetProperty("services").EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString()!, x => x.GetProperty("bytes").GetInt64());
        Assert.Equal(SteamTotal, services["steam"]);
        Assert.Equal(Slice + 700_000, services["blizzard"]);
        Assert.Equal(0, Objects());
        Assert.Equal(0, _app.Service<CacheStore>().UsedBytes);
        Assert.True(s.GetProperty("completed_at").ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Fresh_files_hint_that_LanCache_still_runs()
    {
        FillLanCache(old: false);
        var s = await Run("check");
        Assert.True(s.GetProperty("check").GetProperty("recent").GetInt64() > 0);
    }

    [Fact]
    public async Task Imported_slices_are_served_from_the_LanCache_files()
    {
        FillLanCache();
        var s = await Run("start");
        var result = s.GetProperty("result");
        Assert.True(result.GetProperty("imported").GetInt64() == 5, s.ToString());
        Assert.True(s.GetProperty("completed_at").GetInt64() > 0);
        Assert.False(s.GetProperty("resumable").GetBoolean());
        var store = _app.Service<CacheStore>();
        Assert.Equal(SteamTotal + Slice + 700_000, store.UsedBytes);

        // Steam: whole file and a range inside the middle slice, nothing from the internet
        var full = await _app.Get("cache1-fra1.steamcontent.com", Chunk, agent: SteamAgent);
        Assert.Equal(200, full.Status);
        Assert.Equal(FakeCdn.Content(0, SteamTotal), full.Body);
        Assert.Equal("application/x-steam-chunk", full.Headers.ContentType.ToString());
        var part = await _app.Get("cache1-fra1.steamcontent.com", Chunk, $"bytes={Slice + 100}-{Slice + 199}", SteamAgent);
        Assert.Equal(206, part.Status);
        Assert.Equal(FakeCdn.Content(Slice + 100, 100), part.Body);
        var across = await _app.Get("cache1-fra1.steamcontent.com", Chunk, $"bytes={Slice - 10}-{2 * Slice + 9}", SteamAgent);
        Assert.Equal(FakeCdn.Content(Slice - 10, Slice + 20), across.Body);

        // the host-keyed one, asked for through another Blizzard CDN host
        var small = await _app.Get("level3.blizzard.com", "/file/700000", "bytes=10-19");
        Assert.Equal(FakeCdn.Content(10, 10), small.Body);
        Assert.Empty(_cdn.Requests);

        // Blizzard by platform name: slice 0 from the file, slice 1 from the internet
        var blizz = await _app.Get("level3.blizzard.com", BlizzPath);
        Assert.Equal(FakeCdn.Content(0, BlizzTotal), blizz.Body);
        Assert.Equal(1, _cdn.Requests[BlizzPath]);
        Assert.Equal($"bytes={Slice}-{2 * Slice - 1}", Assert.Single(_cdn.Ranges));
    }

    [Fact]
    public async Task Running_it_again_adds_only_what_is_new()
    {
        FillLanCache();
        await Run("start");
        var used = _app.Service<CacheStore>().UsedBytes;
        NginxFixture.WriteSlice(Path.Combine(Lan, "cache"), "steam", "/depot/228990/chunk/new", 4000, 0, FakeCdn.Content);
        var again = (await Run("start")).GetProperty("result");
        Assert.Equal(1, again.GetProperty("imported").GetInt64());
        Assert.Equal(5, Skipped(again, "known"));
        Assert.Equal(used + 4000, _app.Service<CacheStore>().UsedBytes);
        using var c = _app.Service<Db>().Open();
        Assert.Equal(used + 4000, c.ExecuteScalar<long>("SELECT SUM(stored_bytes) FROM cache_objects"));
        Assert.Equal(6, c.ExecuteScalar<long>("SELECT SUM(slice_count) FROM cache_objects"));
    }

    [Fact]
    public async Task An_interrupted_import_continues_after_its_checkpoint()
    {
        // two top folders: pretend the first one was done when the import stopped
        var cache = Path.Combine(Lan, "cache");
        var paths = Enumerable.Range(0, 40).Select(i => NginxFixture.WriteSlice(cache, "steam", $"/depot/1/chunk/{i:x40}", 1000, 0, FakeCdn.Content)).ToList();
        var dirs = paths.Select(p => Path.GetRelativePath(Lan, Path.GetDirectoryName(p)!).Replace('\\', '/')).Distinct().Order(StringComparer.Ordinal).ToList();
        var done = dirs[dirs.Count / 2];
        _app.Service<Settings>().Set("import.checkpoint", new { Dir = done, Report = new ImportReport { Mode = "import", Files = 999 } });

        var result = (await Run("start")).GetProperty("result");
        var after = paths.Count(p => string.CompareOrdinal(Path.GetRelativePath(Lan, Path.GetDirectoryName(p)!).Replace('\\', '/'), done) > 0);
        Assert.Equal(after, result.GetProperty("imported").GetInt64());
        Assert.Equal(999 + after, result.GetProperty("files").GetInt64());
        Assert.True(after is > 0 and < 40);
    }

    [Fact]
    public async Task After_the_import_its_files_are_deleted_on_eviction_but_nothing_outside()
    {
        FillLanCache();
        var store = _app.Service<CacheStore>();
        var importer = _app.Service<LanCacheImporter>();
        var inside = Directory.EnumerateFiles(Path.Combine(Lan, "cache"), "*", SearchOption.AllDirectories).First(f => NginxCacheFile.ByName(Path.GetFileName(f)) is null);
        Assert.False(importer.OwnsFile(inside)); // not before the import is complete

        await Run("start");
        Assert.True(importer.OwnsFile(inside));
        Assert.False(importer.OwnsFile(Path.Combine(_dir, "elsewhere", "x")));
        Assert.False(importer.OwnsFile(Path.Combine(Lan, "..", "lancache-other", "x")));
        Assert.False(importer.OwnsFile(Lan + "-other/x"));

        // a slice whose file lies outside the import folder (never written by the import, but who knows)
        var outside = Path.Combine(_dir, "outside.bin");
        await File.WriteAllBytesAsync(outside, new byte[100]);
        long[] ids;
        using (var c = _app.Service<Db>().Open())
        {
            var steamId = c.ExecuteScalar<long>("SELECT id FROM cache_objects WHERE ident = 'steam'");
            c.Execute("INSERT INTO cache_slices (object_id, idx, size, file, data_offset) VALUES (@steamId, 9, 100, @outside, 0)", new { steamId, outside });
            ids = c.Query<long>("SELECT id FROM cache_objects").ToArray();
        }
        store.Delete(ids);
        Assert.DoesNotContain(Directory.EnumerateFiles(Path.Combine(Lan, "cache"), "*", SearchOption.AllDirectories), f => NginxCacheFile.Parse(f).Entry is not null);
        Assert.True(File.Exists(outside));
        Assert.True(File.Exists(Path.Combine(Lan, "readme.txt")));
    }

    [Fact]
    public async Task Files_Gamestash_could_not_delete_later_stop_the_import()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = NginxFixture.WriteSlice(Path.Combine(Lan, "cache"), "steam", Chunk, SteamTotal, 0, FakeCdn.Content);
        var leaf = Path.GetDirectoryName(path)!;
        File.SetUnixFileMode(leaf, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.True((await Run("check")).GetProperty("check").GetProperty("read_only").GetBoolean());
            var result = (await Run("start")).GetProperty("result");
            Assert.Equal("readonly", result.GetProperty("error").GetString());
            Assert.Equal(0, Objects());
        }
        finally
        {
            File.SetUnixFileMode(leaf, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task Only_admins_see_the_folder_and_its_state()
    {
        var anon = _app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/admin/import")).StatusCode);
        var s = await (await _web.GetAsync("/api/admin/import")).Json();
        Assert.Equal(Path.GetFullPath(Lan), s.GetProperty("dir").GetString());
        Assert.True(s.GetProperty("dir_exists").GetBoolean());
        Assert.True(s.GetProperty("writable").GetBoolean());
        Assert.False(s.GetProperty("running").GetBoolean());
    }

    [Fact]
    public async Task Percent_encoded_urls_imported_from_nginx_hit_the_cache()
    {
        var cache = Path.Combine(Lan, "cache");
        const long size = 6000;
        NginxFixture.WriteSlice(cache, "blizzard", "/content/My Game/patch (1).bin", size, 0, FakeCdn.Content);
        await Run("start");

        var hit = await _app.Get("level3.blizzard.com", "/content/My Game/patch (1).bin", rawTarget: "/content/My%20Game/patch%20(1).bin");
        Assert.Equal(200, hit.Status);
        Assert.Equal(FakeCdn.Content(0, size), hit.Body);
        Assert.Empty(_cdn.Requests);
    }

    [Fact]
    public async Task Readonly_cache_subdir_is_detected_even_when_top_level_dir_has_writable_files()
    {
        if (OperatingSystem.IsWindows()) return;
        await File.WriteAllTextAsync(Path.Combine(Lan, "readme.txt"), "top-level writable file");
        var path = NginxFixture.WriteSlice(Path.Combine(Lan, "cache"), "steam", Chunk, SteamTotal, 0, FakeCdn.Content);
        var leaf = Path.GetDirectoryName(path)!;
        File.SetUnixFileMode(leaf, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.True((await Run("check")).GetProperty("check").GetProperty("read_only").GetBoolean());
            var result = (await Run("start")).GetProperty("result");
            Assert.Equal("readonly", result.GetProperty("error").GetString());
            Assert.Equal(0, Objects());
        }
        finally
        {
            File.SetUnixFileMode(leaf, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task Imported_files_stay_owned_after_partial_import_and_after_removing_import_dir()
    {
        var cache = Path.Combine(Lan, "cache");
        var fileA = NginxFixture.WriteSlice(cache, "steam", "/depot/228990/chunk/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 2000, 0, FakeCdn.Content);
        var fileB = NginxFixture.WriteSlice(cache, "steam", "/depot/228990/chunk/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", 3000, 0, FakeCdn.Content);
        await Run("start");

        // Simulate partial/interrupted state (completed_at removed) + restart without GAMESTASH_IMPORT_DIR
        using (var c = _app.Service<Db>().Open())
            c.Execute("DELETE FROM settings WHERE key = 'import.completed_at'");
        _web.Dispose();
        _app.Dispose();

        _app = new ImportApp(_cdn.Port, importDir: null, _dir);
        _web = _app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var importer = _app.Service<LanCacheImporter>();
        var store = _app.Service<CacheStore>();
        Assert.True(importer.OwnsFile(fileA));
        Assert.True(importer.OwnsFile(fileB));

        long[] ids;
        using (var c = _app.Service<Db>().Open())
            ids = c.Query<long>("SELECT id FROM cache_objects").ToArray();
        store.Delete(ids);
        Assert.False(File.Exists(fileA));
        Assert.False(File.Exists(fileB));
        Assert.Equal(0, store.UsedBytes);
    }

    [Fact]
    public async Task Import_handles_multiple_small_batches_cleanly()
    {
        Assert.InRange(LanCacheImporter.BatchFiles, 250, 500);
        var cache = Path.Combine(Lan, "cache");
        for (var i = 0; i < 550; i++)
            NginxFixture.WriteSlice(cache, "steam", $"/depot/228990/chunk/{i:x40}", 200, 0, FakeCdn.Content);
        var res = (await Run("start")).GetProperty("result");
        Assert.Equal(550, res.GetProperty("imported").GetInt64());
        Assert.Equal(550 * 200, _app.Service<CacheStore>().UsedBytes);
    }
}

public sealed class ImportWithoutFolderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", "import-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task A_missing_folder_is_reported()
    {
        using var app = new ImportApp(1, Path.Combine(_dir, "not-mounted"), _dir);
        using var web = await app.Admin();
        var s = await (await web.GetAsync("/api/admin/import")).Json();
        Assert.False(s.GetProperty("dir_exists").GetBoolean());
        Assert.Equal("import_dir_missing", await (await web.PostAsync("/api/admin/import/check", null)).Error(HttpStatusCode.BadRequest));
    }

    [Fact]
    public async Task The_cache_folder_itself_is_refused()
    {
        using var app = new ImportApp(1, Path.Combine(_dir, "cache"), _dir);
        using var web = await app.Admin();
        Assert.Equal("import_overlaps", await (await web.PostAsync("/api/admin/import/check", null)).Error(HttpStatusCode.BadRequest));
    }

    [Fact]
    public async Task A_read_only_folder_can_be_checked_but_not_imported()
    {
        if (OperatingSystem.IsWindows()) return;
        var lan = Path.Combine(_dir, "ro");
        Directory.CreateDirectory(lan);
        using var app = new ImportApp(1, lan, _dir);
        using var web = await app.Admin();
        File.SetUnixFileMode(lan, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Equal("import_readonly", await (await web.PostAsync("/api/admin/import/start", null)).Error(HttpStatusCode.BadRequest));
            Assert.Equal(HttpStatusCode.Accepted, (await web.PostAsync("/api/admin/import/check", null)).StatusCode);
            await app.Service<LanCacheImporter>().Idle();
        }
        finally
        {
            File.SetUnixFileMode(lan, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
