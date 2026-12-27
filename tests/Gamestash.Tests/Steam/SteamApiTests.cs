using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Gamestash.Data;
using Gamestash.Notify;
using Gamestash.Prefill;
using Gamestash.Steam;

namespace Gamestash.Tests.Steam;

public sealed class SteamApiTests : IDisposable
{
    private const ulong SamId = 76561198000000001;
    private readonly SteamApp _app = new();

    public void Dispose() => _app.Dispose();

    private async Task<HttpClient> Admin()
    {
        var c = _app.Browser();
        await (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();
        return c;
    }

    private async Task<HttpClient> User(HttpClient admin, string name)
    {
        var r = await (await admin.Post("/api/admin/users", new { display_name = name, username = name })).Json();
        var c = _app.Browser();
        await (await c.Post("/api/auth/login", new { username = name, password = r.GetProperty("password").GetString() })).Json();
        await (await c.Put("/api/auth/me/password", new { current = r.GetProperty("password").GetString(), @new = "langesPasswort1" })).Json();
        return c;
    }

    private static async Task<JsonElement> Until(Func<Task<JsonElement>> get, Func<JsonElement, bool> ok)
    {
        // up to 20 s: a full parallel test run can slow the background work down
        for (var i = 0; i < 400; i++)
        {
            var v = await get();
            if (ok(v)) return v;
            await Task.Delay(50);
        }
        return await get();
    }

    /// <summary>Links Sam's Steam account through the QR flow and waits until the library is there.</summary>
    private async Task<(HttpClient Admin, string Token)> Linked()
    {
        var admin = await Admin();
        var token = FakeSteam.Token(SamId);
        _app.Steam.Licenses[token] = [new LicenseInfo(100, 0, 0, DateTimeOffset.UtcNow.AddYears(-1))];

        var start = await (await admin.Post("/api/steam/login/qr")).Json();
        Assert.Equal("qr", start.GetProperty("state").GetString());
        Assert.Equal("https://s.team/q/1/1111", start.GetProperty("url").GetString());
        Assert.True(start.GetProperty("qr").GetArrayLength() > 20);
        _app.Steam.Qr!.Rotate();
        Assert.Equal("https://s.team/q/1/2222", (await (await admin.GetAsync("/api/steam/login")).Json()).GetProperty("url").GetString());

        _app.Steam.Qr.Done.SetResult(new SteamLoginResult("sam_steam", token));
        var done = await Until(async () => await (await admin.GetAsync("/api/steam/login")).Json(), v => v.GetProperty("state").GetString() == "done");
        Assert.Equal("done", done.GetProperty("state").GetString());

        await Until(async () => (await (await admin.GetAsync("/api/steam/accounts")).Json())[0],
            a => a.GetProperty("state").GetString() == "connected" && a.GetProperty("games").GetInt32() > 0);
        return (admin, token);
    }

    private void Cache(uint depot, ChunkRef chunk, long lastAccess = 0) =>
        CacheUri(depot, $"/depot/{depot}/chunk/{chunk.Sha}", chunk.Compressed, lastAccess);

    private void CacheUri(uint depot, string uri, long size, long lastAccess = 0)
    {
        using var c = _app.Get<Db>().Open();
        c.Execute(
            """
            INSERT INTO cache_objects (ident, uri, service, host, grp, total, stored_bytes, slice_count, created_at, last_access)
            VALUES ('steam', @uri, 'steam', 'cache.example', @grp, @size, @size, 1, 0, @lastAccess)
            """,
            new { uri, grp = depot.ToString(), size, lastAccess });
    }

    private bool Cached(string uri)
    {
        using var c = _app.Get<Db>().Open();
        return c.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_objects WHERE uri = @uri", new { uri }) > 0;
    }

    private async Task<Gamestash.Manage.StorageJob> Tidied()
    {
        var job = _app.Get<Gamestash.Manage.Tidy>().Start(1);
        for (var i = 0; i < 200 && !job.Finished; i++) await Task.Delay(25);
        Assert.Equal("done", job.State);
        return job;
    }

    [Fact]
    public async Task Load_respects_licenses_and_the_games_own_manifests_for_depots_from_other_apps()
    {
        _app.Steam.Packages[100] = [500];
        _app.Steam.Apps[500] = SteamKit2.KeyValue.LoadFromString("""
            "appinfo" {
              "common" { "name" "Test" "type" "Game" }
              "depots" {
                "228990" { "depotfromapp" "228980" "sharedinstall" "1" }
                "601" { "depotfromapp" "600" "manifests" { "public" { "gid" "61" } } }
                "701" { "depotfromapp" "700" "manifests" { "public" { "gid" "71" } } }
                "801" { "depotfromapp" "800" "manifests" { "public" { "gid" "81" } } }
              }
            }
            """)!;
        // App 600 lists a different manifest, 700 is unavailable, 801 isn't licensed.
        _app.Steam.Apps[600] = KeyValueGame(600, "Source");
        _app.Steam.Apps[800] = KeyValueGame(800, "Demo");
        var (admin, _) = await Linked();
        _app.Get<SteamStore>().SavePackages([new PackageInfo(100, 2, [500], [601, 701])]);
        _app.Get<SteamLibrary>().Rebuild();

        await (await admin.Post("/api/steam/games/500/load", new { follow = true })).Json();
        Assert.Contains((600u, 601u, 61UL), _app.Steam.ManifestDownloads);
        Assert.Contains((700u, 701u, 71UL), _app.Steam.ManifestDownloads);
        Assert.DoesNotContain(_app.Steam.ManifestDownloads, m => m.Depot == 801);
        var job = Assert.Single(_app.Queue.Jobs);
        Assert.Equal(["228990", "601", "701"], job.Items.Select(i => i.Path.Split('/')[2]).Distinct().Order());
        var tidy = SteamOldVersions.DepotsOf(_app.Get<SteamLibrary>().Current);
        Assert.False(tidy.ContainsKey(601)); // source version 77 must not evict version 61
        Assert.True(tidy.ContainsKey(228990));
    }

    [Fact]
    public async Task Link_an_account_see_the_library_and_load_a_game()
    {
        var (admin, token) = await Linked();

        var accounts = await (await admin.GetAsync("/api/steam/accounts")).Json();
        var acc = accounts[0];
        Assert.Equal(SamId.ToString(), acc.GetProperty("steam_id").GetString());
        Assert.Equal("sam_steam (Steam)", acc.GetProperty("persona_name").GetString());
        Assert.Equal(2, acc.GetProperty("games").GetInt32());

        // only the encrypted token is stored
        using (var c = _app.Get<Db>().Open())
        {
            var stored = c.ExecuteScalar<string>("SELECT token FROM steam_accounts");
            Assert.StartsWith("v1:", stored);
            Assert.DoesNotContain(token.Split('.')[1], stored);
        }

        var lib = await (await admin.GetAsync("/api/steam/games")).Json();
        var games = lib.GetProperty("games").EnumerateArray().ToList();
        Assert.Equal(["Counter-Strike 2", "Team Fortress 2"], games.Select(g => g.GetProperty("name").GetString()));
        var tf2 = games[1];
        Assert.Equal("sam_steam (Steam)", tf2.GetProperty("owners")[0].GetProperty("name").GetString());
        Assert.False(tf2.GetProperty("exact").GetBoolean());
        Assert.Equal(0, tf2.GetProperty("cached").GetInt64());
        Assert.True(tf2.GetProperty("last_played").GetInt64() > 0);

        // part of the German depot is in the cache already
        var german = FakeSteam.MakeManifest(446, ManifestOf(440, 446));
        Cache(446, german.Chunks[0]);

        var check = await (await admin.Post("/api/steam/games/440/check")).Json();
        Assert.True(check.GetProperty("exact").GetBoolean());
        Assert.Equal(1000, check.GetProperty("cached").GetInt64());
        // five depots (incl. the shared redistributable) with 3 made-up chunks of 1+2+3 kB each
        Assert.Equal(5 * 6000, check.GetProperty("total").GetInt64());

        var preview = await (await admin.GetAsync("/api/steam/games/440/preview")).Json();
        Assert.Equal(29000, preview.GetProperty("download").GetInt64());
        Assert.Equal(14, preview.GetProperty("missing_chunks").GetInt32());
        Assert.Equal(2_000_000_000, preview.GetProperty("finish").GetInt64());

        // manifests are fetched once, then read from disk
        var downloads = _app.Steam.ManifestDownloads.Count;
        Assert.Equal(5, downloads);
        Assert.Contains(_app.Steam.ManifestDownloads, d => d.Depot == 228990 && d.App == 228980);

        await (await admin.Post("/api/steam/games/440/load", new { follow = true })).Json();
        Assert.Equal(downloads, _app.Steam.ManifestDownloads.Count);
        var job = Assert.Single(_app.Queue.Jobs);
        Assert.Equal("steam", job.Service);
        Assert.Equal("steam", job.Ident);
        Assert.Equal("440", job.GameId);
        Assert.Equal("Team Fortress 2", job.Title);
        Assert.Equal(PrefillReason.Install, job.Reason);
        Assert.Equal(new KeyValuePair<string, string>("User-Agent", "Valve/Steam HTTP Client 1.0"), Assert.Single(job.Headers));
        Assert.Equal(14, job.Items.Count);
        Assert.DoesNotContain(job.Items, i => i.Path.EndsWith(german.Chunks[0].Sha, StringComparison.Ordinal));
        Assert.All(job.Items, i => Assert.Matches("^/depot/\\d+/chunk/[0-9a-f]{40}$", i.Path));
        Assert.Contains(job.Items, i => i.Path == $"/depot/446/chunk/{german.Chunks[1].Sha}" && i.Size == 2000);

        var followed = (await (await admin.GetAsync("/api/steam/games/440")).Json()).GetProperty("game");
        Assert.True(followed.GetProperty("follow").GetBoolean());

        // switched off: what is queued for it stops, and following it again loads it anew
        var off = await (await admin.Put("/api/steam/games/440/follow", new { follow = false })).Json();
        Assert.Equal(0, off.GetProperty("cancelled").GetInt32());
        Assert.Contains(("steam", "440"), _app.Queue.Cancelled);
        Assert.Null(_app.Get<SteamStore>().Game(440)!.Loaded);
        _app.Queue.Jobs.Clear();
        await (await admin.Post("/api/steam/games/440/load", new { follow = true })).Json();
        job = Assert.Single(_app.Queue.Jobs);

        // the engine loaded everything; then the game gets an update: only the changed depot's new chunks are queued
        foreach (var item in job.Items)
        {
            var parts = item.Path.Split('/');
            Cache(uint.Parse(parts[2]), new ChunkRef(parts[4], (uint)item.Size, 0));
        }
        var watcher = _app.Get<SteamWatcher>();
        var session = _app.Steam.Sessions["sam_steam"];
        await watcher.ChangesAsync(session, default);
        var newManifest = _app.Steam.Bump(440, 441);
        await watcher.ChangesAsync(session, default);
        var update = _app.Queue.Jobs[^1];
        Assert.Equal(PrefillReason.Update, update.Reason);
        Assert.Equal(3, update.Items.Count);
        Assert.All(update.Items, i => Assert.StartsWith("/depot/441/chunk/", i.Path));
        Assert.Contains(_app.Steam.ManifestDownloads, d => d.Depot == 441 && d.Manifest == newManifest);
        // played three days ago: higher priority than a plain update
        Assert.True(update.Priority > Rules.Priority(PrefillReason.Update, null, DateTimeOffset.UtcNow));

        // "ask" mode: the next update waits for a click
        (await admin.Put("/api/steam/games/440/settings", new { update_mode = "ask" })).EnsureSuccessStatusCode();
        var jobs = _app.Queue.Jobs.Count;
        _app.Steam.Bump(440, 441);
        await watcher.ChangesAsync(session, default);
        Assert.Equal(jobs, _app.Queue.Jobs.Count);
        var pending = (await (await admin.GetAsync("/api/steam/games/440")).Json()).GetProperty("game").GetProperty("pending");
        Assert.Equal(6000, pending.GetProperty("bytes").GetInt64());
        await (await admin.Post("/api/steam/games/440/pending")).Json();
        Assert.Equal(jobs + 1, _app.Queue.Jobs.Count);
        Assert.Equal(JsonValueKind.Null, (await (await admin.GetAsync("/api/steam/games/440")).Json()).GetProperty("game").GetProperty("pending").ValueKind);

        // "never": nothing happens
        (await admin.Put("/api/steam/games/440/settings", new { update_mode = "never" })).EnsureSuccessStatusCode();
        _app.Steam.Bump(440, 441);
        await watcher.ChangesAsync(session, default);
        Assert.Equal(jobs + 1, _app.Queue.Jobs.Count);
    }

    [Fact]
    public async Task Tidying_up_removes_what_only_earlier_versions_needed()
    {
        var (admin, _) = await Linked();
        var revisions = _app.Get<Gamestash.Web.Changes>().Current;
        await (await admin.Post("/api/steam/games/440/load", new { follow = true })).Json();
        // following and loading tells open pages to reload
        Assert.True(_app.Get<Gamestash.Web.Changes>().Current.Games > revisions.Games);
        foreach (var item in Assert.Single(_app.Queue.Jobs).Items)
        {
            var parts = item.Path.Split('/');
            Cache(uint.Parse(parts[2]), new ChunkRef(parts[4], (uint)item.Size, 0));
        }
        var oldGid = ManifestOf(440, 441);
        var old = FakeSteam.MakeManifest(441, oldGid);
        CacheUri(441, $"/depot/441/manifest/{oldGid}/5/1234", 500);

        // a new version: its chunks come in, the old ones stay behind
        var watcher = _app.Get<SteamWatcher>();
        var session = _app.Steam.Sessions["sam_steam"];
        await watcher.ChangesAsync(session, default);
        var newGid = _app.Steam.Bump(440, 441);
        await watcher.ChangesAsync(session, default);
        var current = FakeSteam.MakeManifest(441, newGid);
        foreach (var chunk in current.Chunks) Cache(441, chunk);
        CacheUri(441, $"/depot/441/manifest/{newGid}/5/5678", 500);
        // a PC read one of the old chunks yesterday (maybe still installing): it stays for now
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using (var c = _app.Get<Db>().Open())
            c.Execute("UPDATE cache_objects SET last_access = @now WHERE uri = @uri", new { now = now - 86400, uri = $"/depot/441/chunk/{old.Chunks[2].Sha}" });
        // something that is neither chunk nor manifest is left alone, as is an entry for another depot
        CacheUri(441, "/depot/441/patch/1/2", 700);
        // the old manifest file was fetched long ago
        var manifests = _app.Get<ManifestStore>();
        foreach (var f in Directory.EnumerateFiles(Path.Combine(manifests.Dir, "441"), $"{oldGid}.*"))
            File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-30));

        // the beta "prerelease" is still on the old version: it is current there, so it stays
        await Tidied();
        Assert.True(Cached($"/depot/441/chunk/{old.Chunks[0].Sha}"));
        Assert.True(Cached($"/depot/441/manifest/{oldGid}/5/1234"));

        // the beta moves on too: now the old version is gone everywhere
        _app.Steam.Apps[440]["depots"]["441"]["manifests"]["prerelease"]["gid"].Value = newGid.ToString();
        _app.Steam.ChangeNumber++;
        await watcher.ChangesAsync(session, default);
        var job = await Tidied();

        Assert.False(Cached($"/depot/441/chunk/{old.Chunks[0].Sha}"));
        Assert.False(Cached($"/depot/441/chunk/{old.Chunks[1].Sha}"));
        Assert.True(Cached($"/depot/441/chunk/{old.Chunks[2].Sha}"));
        Assert.All(current.Chunks, ch => Assert.True(Cached($"/depot/441/chunk/{ch.Sha}")));
        Assert.False(Cached($"/depot/441/manifest/{oldGid}/5/1234"));
        Assert.True(Cached($"/depot/441/manifest/{newGid}/5/5678"));
        Assert.True(Cached("/depot/441/patch/1/2"));
        // the other depots are current: untouched
        var german = FakeSteam.MakeManifest(446, ManifestOf(440, 446));
        Assert.All(german.Chunks, ch => Assert.True(Cached($"/depot/446/chunk/{ch.Sha}")));
        Assert.False(manifests.Has(441, oldGid));
        Assert.True(manifests.Has(441, newGid));

        var result = Assert.IsType<Gamestash.Manage.TidyResult>(job.Result);
        Assert.Equal(1000 + 2000 + 500, result.Freed);
        Assert.False(result.Auto);
        var tidy = await (await admin.GetAsync("/api/manage/tidy")).Json();
        Assert.True(tidy.GetProperty("auto").GetBoolean());
        Assert.Equal(3500, tidy.GetProperty("last").GetProperty("freed").GetInt64());
        var removal = (await (await admin.GetAsync("/api/manage/removals")).Json())[0];
        Assert.Equal("old", removal.GetProperty("reason").GetString());
        Assert.Equal("441", removal.GetProperty("group").GetString());

        // the followed game was counted again: exact, the new version complete
        var game = (await (await admin.GetAsync("/api/steam/games/440")).Json()).GetProperty("game");
        Assert.True(game.GetProperty("exact").GetBoolean());
        Assert.True(game.GetProperty("complete").GetBoolean());

        // switched off, it doesn't start on its own
        await (await admin.Put("/api/manage/tidy", new { auto = false })).Json();
        Assert.False(_app.Get<Gamestash.Manage.Tidy>().Current.Auto);
    }

    [Fact]
    public async Task A_PCs_library_is_surveyed_for_what_it_could_bring()
    {
        var (admin, _) = await Linked();
        var current = ManifestOf(440, 441).ToString();
        var r = await (await admin.Post("/api/steam/reverse/survey", new
        {
            apps = new object[]
            {
                new { app_id = 440, depots = new Dictionary<string, string> { ["441"] = current } },
                new { app_id = 730, depots = new Dictionary<string, string> { ["2347770"] = "1" } },
                new { app_id = 999999, depots = new Dictionary<string, string>() },
            },
        })).Json();
        var tf2 = r.EnumerateArray().Single(x => x.GetProperty("app_id").GetInt32() == 440);
        Assert.True(tf2.GetProperty("known").GetBoolean());
        Assert.Equal("Team Fortress 2", tf2.GetProperty("name").GetString());
        Assert.True(tf2.GetProperty("same_version").GetBoolean());
        var unknown = r.EnumerateArray().Single(x => x.GetProperty("app_id").GetInt32() == 999999);
        Assert.False(unknown.GetProperty("known").GetBoolean());
        var cs = r.EnumerateArray().Single(x => x.GetProperty("app_id").GetInt32() == 730);
        Assert.True(cs.GetProperty("known").GetBoolean());

        // an older version on the PC: only unchanged files will fit
        var old = await (await admin.Post("/api/steam/reverse/survey", new { apps = new[] { new { app_id = 440, depots = new Dictionary<string, string> { ["441"] = "1" } } } })).Json();
        Assert.False(old[0].GetProperty("same_version").GetBoolean());
    }

    [Fact]
    public async Task Without_current_product_info_nothing_is_tidied()
    {
        var (admin, _) = await Linked();
        await (await admin.Post("/api/steam/games/440/check")).Json();
        // a chunk no current manifest has: old, but only once Gamestash knows the versions are current
        var stray = new ChunkRef(new string('a', 40), 4000, 0);
        Cache(441, stray);
        await Tidied();
        Assert.True(Cached($"/depot/441/chunk/{stray.Sha}"));

        await _app.Get<SteamWatcher>().ChangesAsync(_app.Steam.Sessions["sam_steam"], default);
        await Tidied();
        Assert.False(Cached($"/depot/441/chunk/{stray.Sha}"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_followed_game_at_99_percent_repairs_only_the_missing_chunk_once(bool eventFirst)
    {
        await Linked();
        var watcher = _app.Get<SteamWatcher>();
        var store = _app.Get<SteamStore>();
        var jobs = _app.Get<PrefillStore>();
        _app.Get<GameMode>().Set("test", "Test", true, null, null);
        var loader = _app.Get<GameLoader>();
        var (_, chunks, selection) = await loader.CheckAsync(730, default);
        var first = chunks.First(m => m.DepotId == 228990);
        var manifests = _app.Get<ManifestStore>();
        var gid = selection.Single(d => d.DepotId == first.DepotId).Manifest.Gid;
        var manifest = manifests.Load(first.DepotId, gid)!;
        // One small chunk is missing from an otherwise complete game.
        manifests.Save(new DownloadedManifest(manifest with
        {
            Chunks = manifest.Chunks.Select(c => c.Sha == first.Chunk.Sha ? c with { Compressed = 10 } : c).ToList()
        }, null));
        store.SetFollow(730, true);
        await watcher.ReconcileAsync(730, default);
        var job = Assert.Single(_app.Queue.Jobs);
        var id = jobs.Insert(job);
        foreach (var item in jobs.NextItems(id, 0, 1000))
        {
            if (item.Path != first.Path) CacheUri(uint.Parse(item.Path.Split('/')[2]), item.Path, item.Size);
            jobs.FinishItem(item, true, item.Size, item.Size, null);
        }
        Assert.Equal(JobStates.Done, jobs.Complete(id));
        store.SetOverride(730, new GameOverride { UpdateMode = UpdateModes.Ask });
        var finished = new FinishedJob(id, "steam", "730", "done", "install");
        if (eventFirst) await watcher.HandleJobFinishedAsync(finished, 730);
        await watcher.ReconcileAsync(730, default);
        if (!eventFirst) await watcher.HandleJobFinishedAsync(finished, 730);
        Assert.Single(_app.Queue.Jobs);
        var state = SteamStore.CheckedOf(store.Game(730))!;
        Assert.Equal(99, 100 * state.Cached / state.Total);
        Assert.Equal(10, state.Missing);

        store.SetOverride(730, null);
        await watcher.ReconcileAsync(730, default);
        Assert.Equal(2, _app.Queue.Jobs.Count);
        var repair = _app.Queue.Jobs[1];
        Assert.Equal(first.Path, Assert.Single(repair.Items).Path);
        await watcher.ReconcileAsync(730, default);
        Assert.Equal(2, _app.Queue.Jobs.Count);
        var repairId = jobs.Insert(repair);
        var missing = Assert.Single(jobs.NextItems(repairId, 0, 10));
        if (eventFirst) CacheUri(first.DepotId, first.Path, 10);
        jobs.FinishItem(missing, true, missing.Size, missing.Size, null);
        jobs.Complete(repairId);
        await watcher.HandleJobFinishedAsync(new FinishedJob(repairId, "steam", "730", "done", "update"), 730);
        Assert.Equal(eventFirst, SteamStore.CheckedOf(store.Game(730))!.Complete);
        // A persistent gap must not start a loop of identical one-chunk jobs.
        await watcher.ReconcileAsync(730, default);
        Assert.Equal(2, _app.Queue.Jobs.Count);
    }

    [Fact]
    public async Task What_comes_in_after_an_exact_check_shows_without_checking_again()
    {
        var (admin, _) = await Linked();
        var german = FakeSteam.MakeManifest(446, ManifestOf(440, 446));
        Cache(446, german.Chunks[0]);
        var check = await (await admin.Post("/api/steam/games/440/check")).Json();
        Assert.Equal(1000, check.GetProperty("cached").GetInt64());

        // a PC loads more of the game through the cache
        Cache(446, german.Chunks[1]);
        _app.Get<CacheCheck>().DepotBytes(fresh: true);
        var tf2 = (await (await admin.GetAsync("/api/steam/games")).Json()).GetProperty("games").EnumerateArray().Single(g => g.GetProperty("app_id").GetInt32() == 440);
        Assert.Equal(3000, tf2.GetProperty("cached").GetInt64());
        Assert.False(tf2.GetProperty("exact").GetBoolean());

        // once its download went through, the game is counted exactly again
        _app.Queue.Finish(new FinishedJob(1, "steam", "440", "done", "manual"));
        var exact = await Until(async () => (await (await admin.GetAsync("/api/steam/games/440")).Json()).GetProperty("game"), g => g.GetProperty("exact").GetBoolean());
        Assert.Equal(3000, exact.GetProperty("cached").GetInt64());
    }

    private ulong ManifestOf(uint app, uint depot) =>
        ulong.Parse(_app.Steam.Apps[app]["depots"][depot.ToString()]["manifests"]["public"]["gid"].Value!);

    [Fact]
    public async Task Game_mode_follows_what_the_account_plays()
    {
        await Linked();
        var session = _app.Steam.Sessions["sam_steam"];
        session.Play(440);
        session.Play(0);
        Assert.Contains(_app.Signals.Reports, r => r == ($"steam:{SamId}", true, "Team Fortress 2", "440"));
        Assert.Equal(($"steam:{SamId}", false, null, null), _app.Signals.Reports[^1]);
    }

    [Fact]
    public async Task Sweep_during_purchase_does_not_queue_an_extra_install()
    {
        await Linked();
        var watcher = _app.Get<SteamWatcher>();
        var store = _app.Get<SteamStore>();
        store.SetDefaults(store.Defaults() with { LoadPurchases = true });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _app.Queue.BeforeEnqueue = job =>
        {
            if (job.Reason != PrefillReason.Purchase) return Task.CompletedTask;
            started.TrySetResult();
            return resume.Task;
        };

        var purchase = watcher.OnPurchasedAsync([730], default);
        Task sweep;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            sweep = watcher.ReconcileAsync(730, default);
        }
        finally
        {
            resume.TrySetResult();
        }
        await Task.WhenAll(purchase, sweep).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(PrefillReason.Purchase, Assert.Single(_app.Queue.Jobs).Reason);
    }

    [Fact]
    public async Task Purchases_and_games_seen_in_the_cache_are_offered()
    {
        var (admin, _) = await Linked();
        var watcher = _app.Get<SteamWatcher>();

        // a PC loaded CS2 through the cache: suggest keeping it updated
        Cache(2347770, new ChunkRef(new string('a', 40), 100, 100));
        watcher.Suggest();
        var cs2 = (await (await admin.GetAsync("/api/steam/games/730")).Json()).GetProperty("game");
        Assert.Equal("suggested", cs2.GetProperty("mark").GetString());
        (await admin.Post("/api/steam/games/730/dismiss")).EnsureSuccessStatusCode();
        Cache(2347770, new ChunkRef(new string('b', 40), 100, 100));
        watcher.Suggest();
        Assert.Equal("dismissed", (await (await admin.GetAsync("/api/steam/games/730")).Json()).GetProperty("game").GetProperty("mark").GetString());

        // a new purchase: marked as new (the default), or loaded right away with "gekauft heißt laden"
        _app.Steam.Apps[500] = KeyValueGame(500, "Neues Spiel");
        _app.Steam.Packages[200] = [500];
        _app.Steam.Sessions["sam_steam"].Buy(new LicenseInfo(200, 0, 0, DateTimeOffset.UtcNow));
        var fresh = await Until(async () => await (await admin.GetAsync("/api/steam/games")).Json(),
            v => v.GetProperty("games").EnumerateArray().Any(g => g.GetProperty("app_id").GetInt64() == 500 && g.GetProperty("mark").ValueKind == JsonValueKind.String));
        Assert.Equal("new", fresh.GetProperty("games").EnumerateArray().Single(g => g.GetProperty("app_id").GetInt64() == 500).GetProperty("mark").GetString());

        var defaults = await (await admin.GetAsync("/api/steam/settings")).Json();
        Assert.False(defaults.GetProperty("defaults").GetProperty("load_purchases").GetBoolean());
        (await admin.Put("/api/steam/settings", new { update_mode = "auto", played_days = 30, languages = new[] { "german", "english" }, os = new[] { "windows" }, load_purchases = true, suggest_from_cache = true, preload = true })).EnsureSuccessStatusCode();
        _app.Steam.Apps[501] = KeyValueGame(501, "Noch ein Spiel");
        _app.Steam.Packages[201] = [501];
        _app.Steam.Sessions["sam_steam"].Buy(new LicenseInfo(201, 0, 0, DateTimeOffset.UtcNow));
        // under a full parallel test run the purchase can take a few seconds to arrive
        for (var i = 0; i < 400 && !_app.Queue.Jobs.Any(j => j.GameId == "501"); i++) await Task.Delay(50);
        var job = Assert.Single(_app.Queue.Jobs, j => j.GameId == "501");
        Assert.Equal(PrefillReason.Purchase, job.Reason);
    }

    private static SteamKit2.KeyValue KeyValueGame(uint id, string name) => SteamKit2.KeyValue.LoadFromString($$"""
        "appinfo" { "appid" "{{id}}" "common" { "name" "{{name}}" "type" "Game" }
          "depots" { "{{id + 1}}" { "config" { "oslist" "windows" } "manifests" { "public" { "gid" "77" "size" "9000" "download" "6000" } } } } }
        """)!;

    [Fact]
    public async Task Requests_with_quota_and_approval()
    {
        var (admin, _) = await Linked();
        var lena = await User(admin, "lena");
        var lenaId = (await (await lena.GetAsync("/api/auth/state")).Json()).GetProperty("user").GetProperty("id").GetInt64();

        // normal users can't change what is followed
        Assert.Equal("forbidden", await (await lena.Post("/api/steam/games/730/load", new { follow = true })).Error(HttpStatusCode.Forbidden));

        (await admin.Put($"/api/steam/quotas/{lenaId}", new { max_bytes = 1000 })).EnsureSuccessStatusCode();
        Assert.Equal("steam_quota", await (await lena.Post("/api/steam/games/730/request")).Error(HttpStatusCode.BadRequest));

        (await admin.Put($"/api/steam/quotas/{lenaId}", new { max_bytes = (long?)null })).EnsureSuccessStatusCode();
        var req = await (await lena.Post("/api/steam/games/730/request")).Json();
        Assert.Equal("pending", req.GetProperty("status").GetString());
        Assert.Contains(_app.Signals.Notices, n => n.Kind == NoticeKind.GameRequested && n.Title.Contains("Counter-Strike 2"));
        var mine = await (await lena.GetAsync("/api/steam/games")).Json();
        Assert.True(mine.GetProperty("quota_used").GetInt64() > 0);
        Assert.True(mine.GetProperty("games").EnumerateArray().Single(g => g.GetProperty("app_id").GetInt64() == 730).GetProperty("requested").GetProperty("mine").GetBoolean());

        var all = await (await admin.GetAsync("/api/steam/requests")).Json();
        var id = all[0].GetProperty("id").GetInt64();
        Assert.Equal("lena", all[0].GetProperty("user_name").GetString());
        Assert.Equal("unauthenticated", await (await _app.Browser().GetAsync("/api/steam/requests")).Error(HttpStatusCode.Unauthorized));
        Assert.Single((await (await lena.GetAsync("/api/steam/requests")).Json()).EnumerateArray());

        (await admin.Post($"/api/steam/requests/{id}/approve")).EnsureSuccessStatusCode();
        var job = Assert.Single(_app.Queue.Jobs);
        Assert.Equal(PrefillReason.Request, job.Reason);
        Assert.Equal(lenaId, job.RequestedBy);
        Assert.True((await (await admin.GetAsync("/api/steam/games/730")).Json()).GetProperty("game").GetProperty("follow").GetBoolean());
        Assert.Equal("steam_already_followed", await (await lena.Post("/api/steam/games/730/request")).Error(HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Password_login_with_a_steam_guard_code()
    {
        var admin = await Admin();
        Assert.Equal("steam_login_password", (await (await admin.Post("/api/steam/login/password", new { username = "lena", password = "falsch" })).Json()).GetProperty("error").GetString());

        var r = await (await admin.Post("/api/steam/login/password", new { username = "lena", password = "richtig" })).Json();
        Assert.Equal("code", r.GetProperty("state").GetString());
        Assert.Equal("example.com", r.GetProperty("email").GetString());
        r = await (await admin.Post("/api/steam/login/code", new { code = "wrong" })).Json();
        Assert.Equal("code", r.GetProperty("state").GetString());
        Assert.True(r.GetProperty("code_wrong").GetBoolean());
        r = await (await admin.Post("/api/steam/login/code", new { code = "abcde" })).Json();
        r = await Until(async () => await (await admin.GetAsync("/api/steam/login")).Json(), v => v.GetProperty("state").GetString() == "done");
        Assert.Equal("done", r.GetProperty("state").GetString());
        Assert.Single((await (await admin.GetAsync("/api/steam/accounts")).Json()).EnumerateArray());
    }

    [Fact]
    public async Task Unlink_and_a_token_steam_no_longer_accepts()
    {
        var (admin, token) = await Linked();
        var lena = await User(admin, "lena");
        var id = (await (await admin.GetAsync("/api/steam/accounts")).Json())[0].GetProperty("id").GetInt64();
        // other people see neither the account nor can they remove it
        Assert.Empty((await (await lena.GetAsync("/api/steam/accounts")).Json()).EnumerateArray());
        Assert.Equal("forbidden", await (await lena.DeleteAsync($"/api/steam/accounts/{id}")).Error(HttpStatusCode.Forbidden));

        _app.Steam.InvalidTokens.Add(token);
        _app.Steam.Sessions["sam_steam"].Drop();
        var acc = await Until(async () => (await (await admin.GetAsync("/api/steam/accounts")).Json())[0], a => a.GetProperty("state").GetString() == "signin");
        Assert.Equal("signin", acc.GetProperty("state").GetString());

        (await admin.DeleteAsync($"/api/steam/accounts/{id}")).EnsureSuccessStatusCode();
        Assert.Empty((await (await admin.GetAsync("/api/steam/accounts")).Json()).EnumerateArray());
        Assert.Empty((await (await admin.GetAsync("/api/steam/games")).Json()).GetProperty("games").EnumerateArray());
    }

    [Fact]
    public async Task Game_detail_hides_other_users_requests()
    {
        var (admin, _) = await Linked();
        var lena = await User(admin, "lena");
        var max = await User(admin, "max");

        (await lena.Post("/api/steam/games/730/request")).EnsureSuccessStatusCode();

        // max must not see lena's request in game details
        var maxDetail = await (await max.GetAsync("/api/steam/games/730")).Json();
        Assert.Empty(maxDetail.GetProperty("requests").EnumerateArray());

        // lena sees her own request and admin sees it too
        var lenaDetail = await (await lena.GetAsync("/api/steam/games/730")).Json();
        Assert.Equal("lena", Assert.Single(lenaDetail.GetProperty("requests").EnumerateArray()).GetProperty("user_name").GetString());
        var adminDetail = await (await admin.GetAsync("/api/steam/games/730")).Json();
        Assert.Equal("lena", Assert.Single(adminDetail.GetProperty("requests").EnumerateArray()).GetProperty("user_name").GetString());
    }

    [Fact]
    public async Task Deleting_a_user_cancels_their_pending_steam_login_flow()
    {
        var admin = await Admin();
        var lena = await User(admin, "lena");
        var lenaId = (await (await lena.GetAsync("/api/auth/state")).Json()).GetProperty("user").GetProperty("id").GetInt64();

        var qr = await (await lena.Post("/api/steam/login/qr")).Json();
        Assert.Equal("qr", qr.GetProperty("state").GetString());
        Assert.NotNull(_app.Get<SteamLogins>().Get(lenaId));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/admin/users/{lenaId}")).StatusCode);
        Assert.Null(_app.Get<SteamLogins>().Get(lenaId));
    }

    [Fact]
    public async Task Null_lists_and_null_elements_return_bad_request_instead_of_500()
    {
        var (admin, _) = await Linked();

        Task<HttpResponseMessage> PutJson(string url, string json) =>
            admin.PutAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));
        Task<HttpResponseMessage> PostJson(string url, string json) =>
            admin.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.Equal("input_invalid", await (await PutJson("/api/steam/settings", """{"update_mode":"auto","played_days":30,"languages":null,"os":["windows"]}""")).Error(HttpStatusCode.BadRequest));
        Assert.Equal("input_invalid", await (await PutJson("/api/steam/settings", """{"update_mode":"auto","played_days":30,"languages":["english",null],"os":["windows"]}""")).Error(HttpStatusCode.BadRequest));
        Assert.Equal("input_invalid", await (await PutJson("/api/steam/settings", """{"update_mode":"auto","played_days":30,"languages":["english"],"os":null}""")).Error(HttpStatusCode.BadRequest));
        Assert.Equal("input_invalid", await (await PutJson("/api/steam/settings", """{"update_mode":"auto","played_days":30,"languages":["english"],"os":["windows",null]}""")).Error(HttpStatusCode.BadRequest));
        Assert.Equal("input_invalid", await (await PutJson("/api/steam/games/440/settings", """{"languages":[null]}""")).Error(HttpStatusCode.BadRequest));
        Assert.Equal("input_invalid", await (await PutJson("/api/steam/games/440/settings", """{"os":["windows",null]}""")).Error(HttpStatusCode.BadRequest));
        Assert.Equal("input_invalid", await (await PostJson("/api/steam/reverse/survey", """{"apps":[null]}""")).Error(HttpStatusCode.BadRequest));
        Assert.Equal("input_invalid", await (await PutJson("/api/platforms/epicgames/settings", """{"update_mode":"auto","played_days":30,"choices":["en-US",null]}""")).Error(HttpStatusCode.BadRequest));

        using (var c = _app.Get<Db>().Open())
            c.Execute("INSERT INTO platform_games (service, game_id, name, seen_at) VALUES ('epicgames', 'g1', 'Test Game', 0)");
        Assert.Equal("input_invalid", await (await PutJson("/api/platforms/epicgames/games/g1/settings", """{"choices":[null]}""")).Error(HttpStatusCode.BadRequest));
    }
}
