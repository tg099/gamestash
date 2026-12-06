using System.Net;
using System.Text.Json;
using Dapper;
using Gamestash.Data;
using Gamestash.Manage;
using Gamestash.Proxy;

namespace Gamestash.Tests.Manage;

public sealed class ManageTests : IAsyncLifetime
{
    private const string Blizzard = "level3.blizzard.com";
    private const string Epic = "cdn1.epicgames.com";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
    private AnyCdn _cdn = null!;
    private ManageApp _app = null!;

    public async Task InitializeAsync()
    {
        _cdn = await AnyCdn.StartAsync();
        _app = new ManageApp(_cdn.Port, _dir);
    }

    public async Task DisposeAsync()
    {
        _app.Dispose();
        await _cdn.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>Steam: CS2 (depots 731 with two chunks, 732 with one), an unknown depot 999; Battle.net and Epic: one file each.</summary>
    private async Task Fill()
    {
        await _app.Get("cache1.steamcontent.com", "/depot/731/chunk/a_1500000", ManageApp.Steam);
        await _app.Get("cache1.steamcontent.com", "/depot/731/chunk/b_500000", ManageApp.Steam);
        await _app.Get("cache1.steamcontent.com", "/depot/732/chunk/c_300000", ManageApp.Steam);
        await _app.Get("cache1.steamcontent.com", "/depot/999/chunk/d_200000", ManageApp.Steam);
        await _app.Get(Blizzard, "/file/e_2500000");
        await _app.Get(Epic, "/file/f_400000");
    }

    private long Objects(string where)
    {
        using var c = _app.Service<Db>().Open();
        return c.ExecuteScalar<long>($"SELECT COUNT(*) FROM cache_objects WHERE {where}");
    }

    private IEnumerable<string> SliceFiles() =>
        Directory.EnumerateFiles(_app.Service<CacheStore>().Root, "*", SearchOption.AllDirectories).Where(f => !f.Contains(".tmp"));

    [Fact]
    public async Task Storage_is_listed_per_platform_with_the_groups_of_a_game_together()
    {
        await Fill();
        var admin = await _app.Admin();
        var s = await (await admin.GetAsync("/api/manage/storage")).Json();
        var platforms = s.GetProperty("platforms").EnumerateArray().ToDictionary(p => p.GetProperty("service").GetString()!);
        Assert.Equal(2_500_000, platforms["steam"].GetProperty("bytes").GetInt64());
        Assert.Equal(4, platforms["steam"].GetProperty("files").GetInt64());
        Assert.Equal(3, platforms["steam"].GetProperty("groups").GetInt32());
        Assert.Equal(2_500_000, platforms["blizzard"].GetProperty("bytes").GetInt64());
        Assert.True(platforms["epicgames"].GetProperty("last_used").GetInt64() > 0);

        var steam = await (await admin.GetAsync("/api/manage/storage/steam")).Json();
        var items = steam.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        var cs = items[0];
        Assert.Equal("game:730", cs.GetProperty("key").GetString());
        Assert.Equal("Counter-Strike 2", cs.GetProperty("name").GetString());
        Assert.Equal(2_300_000, cs.GetProperty("bytes").GetInt64());
        Assert.Equal(3, cs.GetProperty("files").GetInt64());
        Assert.Equal(["731", "732"], cs.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("group").GetString()));
        Assert.Equal(2_000_000, cs.GetProperty("groups")[0].GetProperty("bytes").GetInt64());
        var unknown = items[1];
        Assert.Equal("group:999", unknown.GetProperty("key").GetString());
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("name").ValueKind);
    }

    [Fact]
    public async Task Normal_users_cannot_manage_storage()
    {
        var admin = await _app.Admin();
        var created = await (await admin.Post("/api/admin/users", new { display_name = "Max", username = "max" })).Json();
        var max = _app.CreateClient(new() { HandleCookies = true });
        max.DefaultRequestHeaders.Add("X-Gamestash", "1");
        await max.Post("/api/auth/login", new { username = "max", password = created.GetProperty("password").GetString() });
        await max.Put("/api/auth/me/password", new { current = created.GetProperty("password").GetString(), @new = "maxPasswort1" });
        Assert.Equal("forbidden", await (await max.GetAsync("/api/manage/storage")).Error(HttpStatusCode.Forbidden));
        Assert.Equal("forbidden", await (await max.DeleteAsync("/api/manage/storage?service=steam")).Error(HttpStatusCode.Forbidden));
        // the names of the PCs are for everyone (live view)
        await (await max.GetAsync("/api/manage/device-names")).Json();
    }

    [Fact]
    public async Task A_game_is_previewed_and_deleted_with_its_files_and_accounting()
    {
        await Fill();
        var admin = await _app.Admin();
        var store = _app.Service<CacheStore>();
        var before = store.UsedBytes;
        var filesBefore = SliceFiles().Count();

        var p = await (await admin.GetAsync("/api/manage/preview?service=steam&game=730")).Json();
        Assert.Equal(2_300_000, p.GetProperty("bytes").GetInt64());
        Assert.Equal(3, p.GetProperty("files").GetInt64());
        // the line speed isn't known yet in a fresh install
        Assert.Equal(JsonValueKind.Null, p.GetProperty("redownload_seconds").ValueKind);

        var job = await (await admin.DeleteAsync("/api/manage/storage?service=steam&game=730")).Json(HttpStatusCode.Accepted);
        var done = await ManageApp.Finished(admin, job);
        Assert.Equal(2_300_000, done.GetProperty("done").GetInt64());
        Assert.Equal(2_300_000, done.GetProperty("result").GetProperty("freed").GetInt64());

        Assert.Equal(before - 2_300_000, store.UsedBytes);
        Assert.Equal(0, Objects("service = 'steam' AND grp IN ('731', '732')"));
        Assert.Equal(1, Objects("service = 'steam' AND grp = '999'"));
        Assert.Equal(filesBefore - 4, SliceFiles().Count()); // 1.5 MB chunk = two slices
        using (var c = _app.Service<Db>().Open())
            Assert.Equal(before - 2_300_000, c.ExecuteScalar<long>("SELECT SUM(stored_bytes) FROM cache_objects"));

        // recorded as removed by the admin
        var removals = await (await admin.GetAsync("/api/manage/removals")).Json();
        var r = removals.EnumerateArray().Where(x => x.GetProperty("reason").GetString() == "manual").ToList();
        Assert.Equal(2, r.Count);
        Assert.All(r, x => Assert.Equal("Sam", x.GetProperty("user_name").GetString()));

        // gone means gone: the next PC loads it from the internet again
        await _app.Get("cache1.steamcontent.com", "/depot/731/chunk/b_500000", ManageApp.Steam);
        Assert.Equal(2, _cdn.Requests["/depot/731/chunk/b_500000"]);
    }

    [Fact]
    public async Task Single_groups_and_whole_platforms_are_deleted()
    {
        await Fill();
        var admin = await _app.Admin();
        var store = _app.Service<CacheStore>();

        var one = await (await admin.GetAsync("/api/manage/preview?service=steam&group=732&group=999")).Json();
        Assert.Equal(500_000, one.GetProperty("bytes").GetInt64());
        await ManageApp.Finished(admin, await (await admin.DeleteAsync("/api/manage/storage?service=steam&group=732")).Json(HttpStatusCode.Accepted));
        Assert.Equal(0, Objects("grp = '732'"));
        Assert.Equal(2, Objects("grp = '731'"));

        var all = await (await admin.GetAsync("/api/manage/preview?service=blizzard")).Json();
        Assert.Equal(2_500_000, all.GetProperty("bytes").GetInt64());
        await ManageApp.Finished(admin, await (await admin.DeleteAsync("/api/manage/storage?service=blizzard")).Json(HttpStatusCode.Accepted));
        Assert.Equal(0, Objects("service = 'blizzard'"));
        Assert.Equal(2_000_000 + 200_000 + 400_000, store.UsedBytes);

        // the browser sees it at once, not a minute later
        var s = await (await admin.GetAsync("/api/manage/storage")).Json();
        Assert.DoesNotContain(s.GetProperty("platforms").EnumerateArray(), p => p.GetProperty("service").GetString() == "blizzard");

        Assert.Equal("manage_nothing_selected", await (await admin.DeleteAsync("/api/manage/storage?service=blizzard")).Error(HttpStatusCode.BadRequest));
        Assert.Equal("manage_nothing_selected", await (await admin.DeleteAsync("/api/manage/storage?service=steam&game=123")).Error(HttpStatusCode.BadRequest));
        Assert.Equal("manage_service_missing", await (await admin.GetAsync("/api/manage/preview")).Error(HttpStatusCode.BadRequest));
    }

    [Fact]
    public async Task The_whole_cache_is_emptied_and_the_queue_stops()
    {
        await Fill();
        var admin = await _app.Admin();
        var store = _app.Service<CacheStore>();
        var removedBefore = store.RemovedAt;
        var queue = _app.Service<Gamestash.Prefill.PrefillStore>();
        _app.Service<Gamestash.Prefill.GameMode>().Set("test", "Test", true, null, null);
        await _app.Service<Gamestash.Prefill.IPrefillQueue>().EnqueueAsync(new Gamestash.Prefill.PrefillJob(
            "steam", "steam", "730", "CS2", Gamestash.Prefill.PrefillReason.Update, 0, null, [],
            [new Gamestash.Prefill.PrefillItem("cache1.steamcontent.com", "/depot/731/chunk/new", 100)]), CancellationToken.None);
        Assert.Single(queue.Open());

        var p = await (await admin.GetAsync("/api/manage/preview/all")).Json();
        Assert.Equal(store.UsedBytes, p.GetProperty("bytes").GetInt64());
        var job = await (await admin.DeleteAsync("/api/manage/storage/all")).Json(HttpStatusCode.Accepted);
        Assert.Equal(JsonValueKind.Null, job.GetProperty("service").ValueKind);
        await ManageApp.Finished(admin, job);

        Assert.Equal(0, store.UsedBytes);
        Assert.Equal(0, Objects("1 = 1"));
        Assert.Empty(SliceFiles());
        Assert.Empty(queue.Open());
        // counts of what was cached made before this no longer hold
        Assert.True(store.RemovedAt >= removedBefore && store.RemovedAt > 0);
    }

    [Fact]
    public async Task The_redownload_time_comes_from_the_learned_line_speed()
    {
        // the line speed is learned over time and kept in the settings; a restart picks it up
        _app.Service<Settings>().Set("traffic.line_bytes_per_second", 5_000_000.0);
        _app.Dispose();
        _app = new ManageApp(_cdn.Port, _dir);
        await Fill();
        var admin = await _app.Admin();
        var p = await (await admin.GetAsync("/api/manage/preview?service=blizzard")).Json();
        Assert.Equal(0.5, p.GetProperty("redownload_seconds").GetDouble(), 3);
        Assert.Equal(5_000_000, p.GetProperty("line_speed").GetDouble());
    }

    [Fact]
    public async Task Suggestions_name_what_was_unused_for_long_and_nothing_else()
    {
        await Fill();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using (var c = _app.Service<Db>().Open())
        {
            c.Execute("UPDATE cache_objects SET last_access = @t WHERE service = 'blizzard'", new { t = now - 200 * 86400L });
            c.Execute("UPDATE cache_objects SET last_access = @t WHERE service = 'steam' AND grp IN ('731', '732')", new { t = now - 100 * 86400L });
        }
        var index = _app.Service<StorageIndex>();
        index.Invalidate();

        // real thresholds: a few MB are not worth a word
        Assert.Empty(Suggestions.For(index, null, now));
        var admin = await _app.Admin();
        Assert.Equal(0, (await (await admin.GetAsync("/api/manage/suggestions")).Json()).GetProperty("suggestions").GetArrayLength());

        var small = new SuggestionRules(180, 1_000_000, 90, 1_000_000, 5, 1);
        var list = Suggestions.For(index, null, now, small);
        var unused = Assert.Single(list, x => x.Kind == "unused");
        Assert.Equal(2_500_000, unused.Bytes);
        Assert.Equal("blizzard", Assert.Single(unused.Items).Service);
        var big = Assert.Single(list, x => x.Kind == "big_unused");
        var cs = Assert.Single(big.Items);
        Assert.Equal("game:730", cs.Item.Key);
        Assert.Equal(2_300_000, big.Bytes);
        // stray files only once the health check found some, and not after they were cleaned
        var health = new IntegrityReport(10, 0, 0, 0, 0, 3, 5_000, 1, 100, false, now);
        Assert.Contains(Suggestions.For(index, health, now, small), x => x.Kind == "stray" && x.Bytes == 5_100);
        Assert.DoesNotContain(Suggestions.For(index, health with { Cleaned = true }, now, small), x => x.Kind == "stray");
    }

    [Fact]
    public async Task The_health_check_fixes_the_index_and_finds_stray_files()
    {
        await Fill();
        var admin = await _app.Admin();
        var store = _app.Service<CacheStore>();
        var before = store.UsedBytes;
        long Id(string uriPart)
        {
            using var c = _app.Service<Db>().Open();
            return c.ExecuteScalar<long>("SELECT id FROM cache_objects WHERE uri LIKE @p", new { p = $"%{uriPart}%" });
        }
        // one file gone, one cut short, one file nobody knows, one forgotten temp file
        File.Delete(store.PathOf("steam", Id("d_200000"), 0));
        var cut = store.PathOf("epicgames", Id("f_400000"), 0);
        using (var f = File.OpenWrite(cut)) f.SetLength(1000);
        var orphan = store.PathOf("blizzard", 987654, 3);
        Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
        await File.WriteAllBytesAsync(orphan, new byte[7000]);
        var temp = Path.Combine(store.TempDir, "leftover");
        await File.WriteAllBytesAsync(temp, new byte[300]);
        var young = store.PathOf("blizzard", 987655, 0);
        Directory.CreateDirectory(Path.GetDirectoryName(young)!);
        await File.WriteAllBytesAsync(young, new byte[10]);
        var foreign = Path.Combine(store.Root, "blizzard", "readme.txt");
        await File.WriteAllTextAsync(foreign, "not ours");
        var old = DateTime.UtcNow.AddHours(-3);
        File.SetLastWriteTimeUtc(orphan, old);
        File.SetLastWriteTimeUtc(temp, old);
        File.SetLastWriteTimeUtc(foreign, old);

        var job = await ManageApp.Finished(admin, await (await admin.Post("/api/manage/integrity-check", new { clean = false })).Json(HttpStatusCode.Accepted));
        var r = job.GetProperty("result");
        Assert.Equal(1, r.GetProperty("missing").GetInt64());
        Assert.Equal(200_000, r.GetProperty("missing_bytes").GetInt64());
        Assert.Equal(1, r.GetProperty("wrong_size").GetInt64());
        Assert.Equal(400_000, r.GetProperty("wrong_size_bytes").GetInt64());
        Assert.Equal(1, r.GetProperty("orphans").GetInt64()); // the young one may be a slice moving in right now
        Assert.Equal(7000, r.GetProperty("orphan_bytes").GetInt64());
        Assert.Equal(1, r.GetProperty("temp_files").GetInt64());
        Assert.Equal(before - 600_000, store.UsedBytes);
        Assert.False(File.Exists(cut));
        Assert.True(File.Exists(orphan)); // only counted so far

        var last = await (await admin.GetAsync("/api/manage/integrity")).Json();
        Assert.Equal(1, last.GetProperty("orphans").GetInt64());

        var cleaned = await ManageApp.Finished(admin, await (await admin.Post("/api/manage/integrity-check", new { clean = true })).Json(HttpStatusCode.Accepted));
        Assert.True(cleaned.GetProperty("result").GetProperty("cleaned").GetBoolean());
        Assert.False(File.Exists(orphan));
        Assert.False(File.Exists(temp));
        Assert.True(File.Exists(young));
        Assert.True(File.Exists(foreign));
        Assert.Equal(before - 600_000, store.UsedBytes);
        // the cached files that are fine still are
        Assert.Equal(2_500_000, await _app.Get(Blizzard, "/file/e_2500000"));
        Assert.Equal(3, _cdn.Requests["/file/e_2500000"]); // three slices, each loaded once
    }

    [Fact]
    public async Task The_health_check_drops_nothing_while_the_disk_is_out_of_reach()
    {
        await Fill();
        await _app.Get(Blizzard, "/file/g_5000000");
        var admin = await _app.Admin();
        var store = _app.Service<CacheStore>();
        var before = store.UsedBytes;
        long slices;
        using (var c = _app.Service<Db>().Open()) slices = c.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_slices");
        Assert.True(slices >= 10, $"{slices}");

        // the disk isn't mounted: the cache folder is there, but empty. Every file would look lost
        foreach (var dir in Directory.GetDirectories(store.Root).Where(d => !Path.GetFileName(d).StartsWith('.')))
            Directory.Delete(dir, recursive: true);
        var job = await ManageApp.Finished(admin, await (await admin.Post("/api/manage/integrity-check", new { clean = false })).Json(HttpStatusCode.Accepted), "failed");
        Assert.Equal(IntegrityCheck.DiskMissing, job.GetProperty("error").GetString());
        Assert.Equal(before, store.UsedBytes);
        using (var c = _app.Service<Db>().Open()) Assert.Equal(slices, c.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_slices"));

        // the cache folder itself gone: not even started
        Directory.Delete(store.Root, recursive: true);
        job = await ManageApp.Finished(admin, await (await admin.Post("/api/manage/integrity-check", new { clean = false })).Json(HttpStatusCode.Accepted), "failed");
        Assert.Equal(IntegrityCheck.DiskMissing, job.GetProperty("error").GetString());
        Assert.Equal(before, store.UsedBytes);
    }

    [Fact]
    public async Task The_size_limit_set_in_the_ui_is_kept_and_honoured()
    {
        var admin = await _app.Admin();
        var store = _app.Service<CacheStore>();
        Assert.Equal("manage_limit_invalid", await (await admin.Put("/api/manage/settings", new { limit_bytes = 5000 })).Error(HttpStatusCode.BadRequest));
        Assert.Equal("manage_limit_invalid", await (await admin.Put("/api/manage/settings", new { limit_bytes = -1 })).Error(HttpStatusCode.BadRequest));

        var s = await (await admin.Put("/api/manage/settings", new { limit_bytes = 5_000_000_000 })).Json();
        Assert.Equal(5_000_000_000, s.GetProperty("limit_override").GetInt64());
        Assert.Equal(5_000_000_000, store.MaxBytes);
        Assert.True(store.LimitBytes <= 5_000_000_000);
        Assert.Equal(5_000_000_000, _app.Service<Settings>().Get<long>(CacheStore.LimitKey));

        // eviction follows the limit, and what it removed shows up in the history
        store.LimitOverride = 2_500_000;
        await Fill();
        store.MakeRoom();
        Assert.True(store.UsedBytes <= 2_500_000 * 0.97, $"{store.UsedBytes}");
        var removals = (await (await admin.GetAsync("/api/manage/settings")).Json()).GetProperty("removals");
        Assert.Contains(removals.EnumerateArray(), x => x.GetProperty("reason").GetString() == "limit" && x.GetProperty("bytes").GetInt64() > 0);

        (await admin.Put("/api/manage/settings", new { limit_bytes = 0 })).EnsureSuccessStatusCode();
        Assert.Equal(0, store.LimitOverride);
        Assert.Equal(0, store.MaxBytes); // back to the environment's (none in tests)
    }

    [Fact]
    public async Task Devices_are_counted_and_named()
    {
        await _app.Get(Blizzard, "/file/g_300000", client: "192.168.1.40");
        await _app.Get(Blizzard, "/file/g_300000", client: "192.168.1.40");
        await _app.Get(Blizzard, "/file/h_100000", client: "192.168.1.41");
        var admin = await _app.Admin();
        var list = (await (await admin.GetAsync("/api/manage/devices")).Json()).EnumerateArray().ToDictionary(d => d.GetProperty("ip").GetString()!);
        Assert.Equal(300_000, list["192.168.1.40"].GetProperty("hit_bytes").GetInt64());
        Assert.Equal(300_000, list["192.168.1.40"].GetProperty("miss_bytes").GetInt64());
        Assert.Equal(100_000, list["192.168.1.41"].GetProperty("miss_bytes").GetInt64());

        // counters keep adding up across flushes
        await _app.Get(Blizzard, "/file/h_100000", client: "192.168.1.41");
        _app.Service<DeviceBook>().Flush();
        var again = (await (await admin.GetAsync("/api/manage/devices")).Json()).EnumerateArray().Single(d => d.GetProperty("ip").GetString() == "192.168.1.41");
        Assert.Equal(100_000, again.GetProperty("hit_bytes").GetInt64());

        (await admin.Put("/api/manage/devices/192.168.1.40", new { name = "Sams PC" })).EnsureSuccessStatusCode();
        var names = await (await admin.GetAsync("/api/manage/device-names")).Json();
        Assert.Equal("Sams PC", names.GetProperty("192.168.1.40").GetString());
        Assert.Equal("not_found", await (await admin.Put("/api/manage/devices/10.0.0.9", new { name = "x" })).Error(HttpStatusCode.NotFound));
        Assert.Equal("manage_name_invalid", await (await admin.Put("/api/manage/devices/192.168.1.40", new { name = new string('x', 61) })).Error(HttpStatusCode.BadRequest));

        (await admin.Put("/api/manage/devices/192.168.1.40", new { name = "" })).EnsureSuccessStatusCode();
        Assert.False((await (await admin.GetAsync("/api/manage/device-names")).Json()).TryGetProperty("192.168.1.40", out _));
    }

    [Fact]
    public async Task The_speed_check_reads_groups_and_keeps_the_result()
    {
        await Fill();
        // scaled down: depot 731 (2 MB) is big enough, 732 and 999 are too small to say anything
        var min = SpeedCheck.MinBytes;
        SpeedCheck.MinBytes = 1_000_000;
        try
        {
            await SpeedCheckRuns();
        }
        finally
        {
            SpeedCheck.MinBytes = min;
        }
    }

    private async Task SpeedCheckRuns()
    {
        var admin = await _app.Admin();
        var job = await ManageApp.Finished(admin, await (await admin.Post("/api/manage/speed-check", new { service = "steam" })).Json(HttpStatusCode.Accepted));
        Assert.Equal(1, job.GetProperty("result").GetProperty("groups").GetInt32());
        Assert.Equal(2, job.GetProperty("result").GetProperty("small").GetInt32());
        Assert.Equal(2_000_000, job.GetProperty("done").GetInt64());

        var steam = await (await admin.GetAsync("/api/manage/storage/steam")).Json();
        var groups = steam.GetProperty("items").EnumerateArray().SelectMany(i => i.GetProperty("groups").EnumerateArray()).ToDictionary(g => g.GetProperty("group").GetString()!);
        Assert.Equal(JsonValueKind.Null, groups["732"].GetProperty("speed").ValueKind);
        Assert.Equal(JsonValueKind.Null, groups["999"].GetProperty("speed").ValueKind);
        var speed = groups["731"].GetProperty("speed");
        Assert.Equal(2_000_000, speed.GetProperty("bytes").GetInt64());
        Assert.True(speed.GetProperty("seconds").GetDouble() > 0);
        Assert.True(speed.GetProperty("bytes_per_second").GetDouble() > 0);
        // just downloaded: those files may well be read from RAM, and the result says so
        Assert.True(speed.GetProperty("maybe_cached").GetBoolean());

        // asking twice while one runs gives the same job; a single group can be checked too
        var one = await (await admin.Post("/api/manage/speed-check", new { service = "blizzard", groups = new[] { Blizzard } })).Json(HttpStatusCode.Accepted);
        var oneDone = await ManageApp.Finished(admin, one);
        Assert.Equal(1, oneDone.GetProperty("result").GetProperty("groups").GetInt32());
    }

    [Fact]
    public async Task Deleting_a_lot_happens_in_small_batches_without_blocking_downloads()
    {
        // more objects than one batch holds
        for (var i = 0; i < StorageJobs.BatchObjects + 10; i++) await _app.Get(Epic, $"/file/n{i}_1000");
        var admin = await _app.Admin();
        var job = await (await admin.DeleteAsync("/api/manage/storage?service=epicgames")).Json(HttpStatusCode.Accepted);
        // a PC keeps downloading meanwhile
        Assert.Equal(300_000, await _app.Get(Blizzard, "/file/k_300000"));
        await ManageApp.Finished(admin, job);
        Assert.Equal(0, Objects("service = 'epicgames'"));
        Assert.Equal(300_000, _app.Service<CacheStore>().UsedBytes);
    }
}
