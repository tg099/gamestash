using System.Net;
using System.Net.Http.Json;
using Gamestash.Platforms;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Tests.Prefill;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests.Platforms;

/// <summary>A platform whose games and files the test decides; it stands in for Epic and Battle.net.</summary>
public sealed class FakePlatform : IGamePlatform
{
    public const string Host = "dl-wot-ak.wargaming.net"; // a host on the "wargaming" list: cache key "wargaming"
    public string Service => "wargaming";
    public IReadOnlyList<KeyValuePair<string, string>> Headers => [];
    public string Version = "v1";
    public List<PrefillItem> Files = [new(Host, "/file/2500000", 2_500_000), new(Host, "/file/3000", 3000)];
    /// <summary>Files that have to be cached before the plan is complete (like Battle.net's indexes).</summary>
    public List<PrefillItem> First = [];
    public int Plans;

    public List<string>? Groups { get; set; }
    public bool ThrowOnPlan { get; set; }
    public Func<PlatformTitle, IReadOnlyList<string>?>? OnGroupsOf { get; set; }

    public Task<IReadOnlyList<PlatformTitle>> TitlesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PlatformTitle>>([new PlatformTitle("game1", "Game One", null, null, Version, ["Sam"], null)]);

    public Task<PlatformPlan> PlanAsync(PlatformTitle title, IReadOnlyList<string>? choices, CancellationToken ct)
    {
        Interlocked.Increment(ref Plans);
        if (ThrowOnPlan) throw new HttpRequestException("simulated outage");
        var groups = Groups ?? [Host];
        if (First.Count > 0 && First.Any(f => !Cached(f.Path)))
            return Task.FromResult(new PlatformPlan(Version, false, First, groups, [], [], Files.Sum(f => f.Size)));
        return Task.FromResult(new PlatformPlan(Version, true, Files, groups, [new PlanOption("deDE", "deDE", 10, true)], [new PlanPart("Game One", Files.Sum(f => f.Size))], Files.Sum(f => f.Size)));
    }

    public Task<IReadOnlyList<string>?> GroupsOfAsync(PlatformTitle title, CancellationToken ct) =>
        Task.FromResult(OnGroupsOf?.Invoke(title));

    public Func<string, bool> Cached = _ => true;

    /// <summary>Like Battle.net: other games' files may lie in the same group.</summary>
    public bool SharedGroups { get; set; }
}

public sealed class PlatformTests : IAsyncLifetime
{
    private FakeCdn _cdn = null!;
    private PrefillApp _app = null!;
    private readonly FakePlatform _platform = new();
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        SliceFetcher.Stall = TimeSpan.FromSeconds(5);
        _cdn = await FakeCdn.StartAsync();
        _app = new PrefillApp(_cdn.Port, extra: s => s.AddPlatform<FakePlatform>("wargaming").AddSingleton(_platform));
        _app.Unleash();
        _admin = await _app.Admin();
        var files = _app.Service<CacheFiles>();
        _platform.Cached = path => files.TryCached("wargaming", path, 1 << 30) is not null;
    }

    public async Task DisposeAsync()
    {
        _app.Dispose();
        await _cdn.DisposeAsync();
    }

    private Task Sync() => _app.Service<PlatformWatcher>().SyncAsync(_app.Service<PlatformLoader>().Platform("wargaming"), CancellationToken.None);

    private async Task<System.Text.Json.JsonElement> Game() =>
        (await (await _admin.GetAsync("/api/platforms/wargaming/games")).Json()).GetProperty("games").EnumerateArray().Single();

    [Fact]
    public async Task A_game_is_listed_checked_loaded_and_then_comes_from_the_cache()
    {
        await Sync();
        var g = await Game();
        Assert.Equal("Game One", g.GetProperty("name").GetString());
        Assert.False(g.GetProperty("follow").GetBoolean());

        var check = await (await _admin.Post("/api/platforms/wargaming/games/game1/check")).Json();
        Assert.Equal(2_503_000, check.GetProperty("total").GetInt64());
        Assert.Equal(0, check.GetProperty("cached").GetInt64());
        var preview = await (await _admin.GetAsync("/api/platforms/wargaming/games/game1/preview")).Json();
        Assert.Equal(2_503_000, preview.GetProperty("download").GetInt64());

        var load = await (await _admin.Post("/api/platforms/wargaming/games/game1/load", new { follow = true })).Json();
        var job = await _app.WaitFor(load.GetProperty("job").GetInt64(), j => j.State == JobStates.Done);
        Assert.Equal(2_503_000, job.BytesFetched);

        await _admin.Post("/api/platforms/wargaming/games/game1/check");
        g = await Game();
        Assert.True(g.GetProperty("follow").GetBoolean());
        Assert.True(g.GetProperty("complete").GetBoolean());
        var pc = await _app.Get(FakePlatform.Host, "/file/2500000");
        Assert.Equal(FakeCdn.Content(0, 2_500_000), pc.Body);
        Assert.Equal(3, _cdn.Requests["/file/2500000"]);

        // the storage view knows the game by its group
        var item = await (await _admin.GetAsync("/api/manage/storage/wargaming")).Json();
        Assert.Contains("Game One", item.ToString());
    }

    private bool Cached(string uri)
    {
        using var c = _app.Service<Gamestash.Data.Db>().Open();
        return Dapper.SqlMapper.ExecuteScalar<long>(c, "SELECT COUNT(*) FROM cache_objects WHERE uri = @uri AND stored_bytes > 0", new { uri }) > 0;
    }

    /// <summary>Version 1 loaded, then version 2 without the big file and with a new one; nothing read by a PC since.</summary>
    private async Task Updated()
    {
        await Sync();
        var first = await (await _admin.Post("/api/platforms/wargaming/games/game1/load", new { follow = true })).Json();
        await _app.WaitFor(first.GetProperty("job").GetInt64(), j => j.State == JobStates.Done);
        _platform.Version = "v2";
        _platform.Files = [new(FakePlatform.Host, "/file/3000", 3000), new(FakePlatform.Host, "/file/4000", 4000)];
        await Sync();
        var queue = _app.Service<PrefillStore>();
        var update = queue.Finished(10).Concat(queue.Open()).Single(j => j.Reason == "update");
        await _app.WaitFor(update.Id, j => j.State == JobStates.Done);
        using var c = _app.Service<Gamestash.Data.Db>().Open();
        Dapper.SqlMapper.Execute(c, "UPDATE cache_objects SET last_access = 0");
    }

    private async Task<Gamestash.Manage.TidyResult> Tidied()
    {
        var job = _app.Service<Gamestash.Manage.Tidy>().Start(null);
        for (var i = 0; i < 400 && !job.Finished; i++) await Task.Delay(25);
        Assert.Equal("done", job.State);
        return Assert.IsType<Gamestash.Manage.TidyResult>(job.Result);
    }

    [Fact]
    public async Task Tidying_up_removes_files_no_current_version_has()
    {
        await Updated();
        var result = await Tidied();
        Assert.Equal(2_500_000, result.Freed);
        Assert.False(Cached("/file/2500000"));
        Assert.True(Cached("/file/3000"));
        Assert.True(Cached("/file/4000"));
        Assert.True((await Game()).GetProperty("complete").GetBoolean());
    }

    [Fact]
    public async Task In_a_shared_folder_only_files_of_earlier_versions_go()
    {
        _platform.SharedGroups = true;
        // another game's file in the same folder, loaded by a PC
        await Sync();
        Assert.Equal(200, (await _app.Get(FakePlatform.Host, "/file/7000")).Status);
        await Updated();

        var result = await Tidied();
        Assert.Equal(2_500_000, result.Freed);
        Assert.False(Cached("/file/2500000"));
        Assert.True(Cached("/file/7000"));
        Assert.True(Cached("/file/3000"));
        Assert.True(Cached("/file/4000"));
        // version 1 is done with: a second round finds nothing more
        Assert.Equal(0, (await Tidied()).Freed);
        Assert.True(Cached("/file/7000"));
    }

    [Fact]
    public async Task A_new_version_of_a_followed_game_is_loaded_or_asked_about_as_its_mode_says()
    {
        await Sync();
        var first = await (await _admin.Post("/api/platforms/wargaming/games/game1/load", new { follow = true })).Json();
        await _app.WaitFor(first.GetProperty("job").GetInt64(), j => j.State == JobStates.Done);

        // auto (the default): the update is queued by itself
        _platform.Version = "v2";
        _platform.Files = [.. _platform.Files, new(FakePlatform.Host, "/file/4000", 4000)];
        await Sync();
        var queue = _app.Service<PrefillStore>();
        var update = queue.Finished(10).Concat(queue.Open()).Single(j => j.Reason == "update");
        var done = await _app.WaitFor(update.Id, j => j.State == JobStates.Done);
        Assert.Equal(4000, done.BytesFetched);

        // ask: shown with its size, loaded when the admin says so
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.Put("/api/platforms/wargaming/games/game1/settings", new { update_mode = "ask" })).StatusCode);
        _platform.Version = "v3";
        _platform.Files = [.. _platform.Files, new(FakePlatform.Host, "/file/5000", 5000)];
        await Sync();
        var g = await Game();
        Assert.Equal(5000, g.GetProperty("pending").GetProperty("bytes").GetInt64());
        Assert.Single(queue.Finished(10).Concat(queue.Open()), j => j.Reason == "update");

        var go = await (await _admin.Post("/api/platforms/wargaming/games/game1/pending")).Json();
        await _app.WaitFor(go.GetProperty("job").GetInt64(), j => j.State == JobStates.Done);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await Game()).GetProperty("pending").ValueKind);
    }

    [Fact]
    public async Task Index_files_come_first_then_the_rest_is_planned_and_loaded()
    {
        _platform.First = [new(FakePlatform.Host, "/file/1500", 1500)];
        await Sync();
        var load = await (await _admin.Post("/api/platforms/wargaming/games/game1/load", new { follow = false })).Json();
        Assert.True(load.GetProperty("staged").GetBoolean());
        await _app.WaitFor(load.GetProperty("job").GetInt64(), j => j.State == JobStates.Done);
        Assert.True((await Game()).GetProperty("staged").GetBoolean());

        await _app.Service<PlatformWatcher>().RoundAsync(CancellationToken.None);
        var queue = _app.Service<PrefillStore>();
        var second = queue.Finished(10).Concat(queue.Open()).Single(j => j.Id != load.GetProperty("job").GetInt64());
        var done = await _app.WaitFor(second.Id, j => j.State == JobStates.Done);
        Assert.Equal(2_503_000, done.BytesFetched);
        Assert.False((await Game()).GetProperty("staged").GetBoolean());
    }

    [Fact]
    public async Task Parts_of_a_file_load_only_those_slices()
    {
        var size = 5 * CacheStore.SliceSize + 1000;
        var job = new PrefillJob("wargaming", "wargaming", "game1", "Archive", PrefillReason.Manual, 0, null, [],
            [new PrefillItem(FakePlatform.Host, $"/file/{size}", 2L * CacheStore.SliceSize, "1,3")]);
        var id = await _app.Service<IPrefillQueue>().EnqueueAsync(job, CancellationToken.None);
        var done = await _app.WaitFor(id, j => j.State == JobStates.Done);
        Assert.Equal(2L * CacheStore.SliceSize, done.BytesFetched);
        Assert.Equal(2, _cdn.Requests[$"/file/{size}"]);
        var meta = _app.Service<CacheStore>().Find("wargaming", $"/file/{size}")!;
        Assert.Equal([1L, 3L], _app.Service<PrefillStore>().CachedSlices(meta.Id).Keys.Order());

        // what a PC then asks for in that range comes from the cache
        var diff = _app.Service<PlatformLoader>().Diff("wargaming", new PlatformPlan("x", true,
            [new PrefillItem(FakePlatform.Host, $"/file/{size}", 3L * CacheStore.SliceSize, "1,2,3")], [FakePlatform.Host], [], [], 0));
        var missing = Assert.Single(diff.Missing);
        Assert.Equal("2", missing.Slices);
    }

    [Fact]
    public async Task Diff_adds_exact_item_size_without_floating_point_truncation()
    {
        // Make sure all slices 0..6 of a 7-slice item are cached and verify item.Size = 29 isn't truncated to 28 by (29.0 / 7 * 7)
        var size = 7 * CacheStore.SliceSize;
        var job = new PrefillJob("wargaming", "wargaming", "game1", "Exact", PrefillReason.Manual, 0, null, [],
            [new PrefillItem(FakePlatform.Host, $"/file/{size}", size, "0-6")]);
        var id = await _app.Service<IPrefillQueue>().EnqueueAsync(job, CancellationToken.None);
        await _app.WaitFor(id, j => j.State == JobStates.Done);

        var (state, missing) = _app.Service<PlatformLoader>().Diff("wargaming", new PlatformPlan("x", true,
            [new PrefillItem(FakePlatform.Host, $"/file/{size}", 29, "0-6")], [FakePlatform.Host], [], [], 29));
        Assert.Empty(missing);
        Assert.Equal(29, state.Cached);
        Assert.True(state.Complete);
    }

    [Fact]
    public async Task Plan_catches_json_exception_as_platform_unreachable()
    {
        await Sync();
        _platform.Files = [];
        var store = _app.Service<PlatformStore>();
        var loader = _app.Service<PlatformLoader>();
        var row = store.Game("wargaming", "game1")!;

        // Inject a platform that throws JsonException
        var broken = new JsonThrowingPlatform();
        var loaderWithBroken = new PlatformLoader(
            [broken], store, _app.Service<PlanHistory>(), _app.Service<Gamestash.Data.Db>(),
            _app.Service<CacheStore>(), _app.Service<IPrefillQueue>(), TimeProvider.System,
            _app.Service<Microsoft.Extensions.Logging.ILogger<PlatformLoader>>());

        var ex = await Assert.ThrowsAsync<Gamestash.Web.ApiException>(() => loaderWithBroken.PlanAsync(row, fresh: true, CancellationToken.None));
        Assert.Equal("platform_unreachable", ex.Code);
    }

    private sealed class JsonThrowingPlatform : IGamePlatform
    {
        public string Service => "wargaming";
        public IReadOnlyList<KeyValuePair<string, string>> Headers => [];
        public Task<IReadOnlyList<PlatformTitle>> TitlesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PlatformTitle>>([]);
        public Task<PlatformPlan> PlanAsync(PlatformTitle title, IReadOnlyList<string>? choices, CancellationToken ct) =>
            throw new System.Text.Json.JsonException("unexpected token");
    }

    [Fact]
    public async Task Loaded_version_is_set_only_after_job_finishes_without_failures_else_schedules_backoff()
    {
        // Point to a missing file so the job fails (ItemsFailed > 0)
        _platform.Files = [new(FakePlatform.Host, "/missing", 1000)];
        await Sync();
        var store = _app.Service<PlatformStore>();
        store.SetFollow("wargaming", "game1", true);

        var load = await (await _admin.Post("/api/platforms/wargaming/games/game1/load", new { follow = true })).Json();
        var jobId = load.GetProperty("job").GetInt64();
        // Immediately after enqueue, Loaded must NOT be set yet
        Assert.Null(store.Game("wargaming", "game1")!.Loaded);

        // The engine commits the job state before notifying the watcher. Wait for both.
        var watcher = _app.Service<PlatformWatcher>();
        var finished = await _app.WaitFor(jobId, j => !JobStates.Open(j.State) && watcher.HasPendingRetry("wargaming", "game1"));
        Assert.True(finished.ItemsFailed > 0 || finished.State == JobStates.Failed);
        // Because ItemsFailed > 0 / Failed, Loaded must still be null and backoff retry must be scheduled
        Assert.Null(store.Game("wargaming", "game1")!.Loaded);
        Assert.True(watcher.HasPendingRetry("wargaming", "game1"));

        // Now fix the file and load again: once Done with ItemsFailed == 0, Loaded IS set
        _platform.Files = [new(FakePlatform.Host, "/file/2000", 2000)];
        var okLoad = await (await _admin.Post("/api/platforms/wargaming/games/game1/load", new { follow = true })).Json();
        var okJob = await _app.WaitFor(okLoad.GetProperty("job").GetInt64(),
            j => j.State == JobStates.Done && !watcher.HasPendingRetry("wargaming", "game1"));
        Assert.Equal(0, okJob.ItemsFailed);
        Assert.Equal("v1", store.Game("wargaming", "game1")!.Loaded);
        Assert.False(watcher.HasPendingRetry("wargaming", "game1"));
    }

    [Fact]
    public async Task Stages_preserve_install_reason_when_queuing_second_stage()
    {
        _platform.First = [new(FakePlatform.Host, "/file/1500", 1500)];
        await Sync();
        var store = _app.Service<PlatformStore>();
        store.SetFollow("wargaming", "game1", true);
        // Sync with Follow=true and Loaded=null queues Stage 1 with PrefillReason.Install
        await Sync();
        var queue = _app.Service<PrefillStore>();
        var stage1 = queue.Open().Concat(queue.Finished(10)).Single(j => j.Reason == "install");
        await _app.WaitFor(stage1.Id, j => j.State == JobStates.Done);

        await _app.Service<PlatformWatcher>().RoundAsync(CancellationToken.None);
        var stage2 = queue.Open().Concat(queue.Finished(10)).Single(j => j.Id != stage1.Id);
        Assert.Equal("install", stage2.Reason);
        await _app.WaitFor(stage2.Id, j => j.State == JobStates.Done);
    }

    [Fact]
    public async Task Shared_groups_tidy_keeps_unplanned_sibling_games()
    {
        _platform.SharedGroups = true;
        // Simulate game1 (planned, v1 -> v2) and sibling game2 (never planned, Groups == null) sharing Host
        await Sync();
        var store = _app.Service<PlatformStore>();
        store.Ensure("wargaming", new PlatformTitle("game2", "Game Two", null, null, "v1", [], null));

        // Cache /file/2500000 (v1 of game1) and /file/7000 (only PC-downloaded for game2)
        await _app.Get(FakePlatform.Host, "/file/7000");
        var first = await (await _admin.Post("/api/platforms/wargaming/games/game1/load", new { follow = true })).Json();
        await _app.WaitFor(first.GetProperty("job").GetInt64(), j => j.State == JobStates.Done);

        // Update game1 to v2 (drops /file/2500000, adds /file/4000). Re-ensure game2 so Sync didn't mark it gone;
        // game2 was never planned (Groups == null), so Tidy must plan it, record its Groups, and protect /file/2500000!
        _platform.Version = "v2";
        _platform.Files = [new(FakePlatform.Host, "/file/3000", 3000), new(FakePlatform.Host, "/file/4000", 4000)];
        await Sync();
        var queue = _app.Service<PrefillStore>();
        var update = queue.Finished(10).Concat(queue.Open()).Single(j => j.Reason == "update");
        await _app.WaitFor(update.Id, j => j.State == JobStates.Done);
        store.Ensure("wargaming", new PlatformTitle("game2", "Game Two", null, null, "v1", [], null));
        _platform.Files = [new(FakePlatform.Host, "/file/2500000", 2_500_000), new(FakePlatform.Host, "/file/3000", 3000)];
        using (var c = _app.Service<Gamestash.Data.Db>().Open())
            Dapper.SqlMapper.Execute(c, "UPDATE cache_objects SET last_access = 0");

        // Now Tidy plans unplanned game2, records its Groups, and keeps /file/2500000 (used by game2) and /file/7000
        await Tidied();
        Assert.NotEmpty(PlatformStore.GroupsOf(store.Game("wargaming", "game2")));
        Assert.True(Cached("/file/2500000"));
        Assert.True(Cached("/file/7000"));
    }

    [Fact]
    public async Task Orphaned_non_shared_build_groups_are_tidied_after_version_change()
    {
        _platform.SharedGroups = false;
        const string oldBuildGroup = "/Builds/Org/o-1/v1/default";
        const string newBuildGroup = "/Builds/Org/o-1/v2/default";
        _platform.Groups = [oldBuildGroup];
        await Sync();

        // Cache v1 files under oldBuildGroup (simulating Epic build folder)
        var store = _app.Service<PlatformStore>();
        var cache = _app.Service<CacheStore>();
        var tmp = cache.NewTempFile();
        File.WriteAllBytes(tmp, FakeCdn.Content(0, 120_000));
        cache.CommitMany(new ObjectKey("wargaming", "/Builds/Org/o-1/v1/default/Chunks/old.chunk", "wargaming", FakePlatform.Host),
            new SliceMeta(120_000, null, null, null), [(0L, tmp, 120_000)]);
        using (var c = _app.Service<Gamestash.Data.Db>().Open())
        {
            Dapper.SqlMapper.Execute(c, "UPDATE cache_objects SET grp = @grp, last_access = 0 WHERE uri = '/Builds/Org/o-1/v1/default/Chunks/old.chunk'",
                new { grp = oldBuildGroup });
        }
        store.SetGroups("wargaming", "game1", [oldBuildGroup]);

        // Game updates to v2 with newBuildGroup, overwriting platform_games.groups (so oldBuildGroup is orphaned in cache_objects)
        _platform.Version = "v2";
        _platform.Groups = [newBuildGroup];
        _platform.Files = [new(FakePlatform.Host, "/Builds/Org/o-1/v2/default/Chunks/new.chunk", 4000)];
        await Sync();
        store.SetGroups("wargaming", "game1", [newBuildGroup]);

        var result = await Tidied();
        Assert.Equal(120_000, result.Freed);
        Assert.False(Cached("/Builds/Org/o-1/v1/default/Chunks/old.chunk"));
    }

    [Fact]
    public async Task Orphaned_non_shared_groups_are_kept_conservatively_when_unplanned_game_fails()
    {
        _platform.SharedGroups = false;
        const string pcInstalledGroup = "/Builds/Org/o-2/pc1/default";
        const string currentGroup = "/Builds/Org/o-1/v1/default";
        _platform.Groups = [currentGroup];
        await Sync();

        var store = _app.Service<PlatformStore>();
        var cache = _app.Service<CacheStore>();
        var tmp = cache.NewTempFile();
        File.WriteAllBytes(tmp, FakeCdn.Content(0, 80_000));
        cache.CommitMany(new ObjectKey("wargaming", "/Builds/Org/o-2/pc1/default/Chunks/pc.chunk", "wargaming", FakePlatform.Host),
            new SliceMeta(80_000, null, null, null), [(0L, tmp, 80_000)]);
        using (var c = _app.Service<Gamestash.Data.Db>().Open())
        {
            Dapper.SqlMapper.Execute(c, "UPDATE cache_objects SET grp = @grp, last_access = 0 WHERE uri = '/Builds/Org/o-2/pc1/default/Chunks/pc.chunk'",
                new { grp = pcInstalledGroup });
        }
        store.SetGroups("wargaming", "game1", [currentGroup]);

        // Unplanned active game2 whose GroupsOfAsync throws -> must NOT delete orphaned pcInstalledGroup
        store.Ensure("wargaming", new PlatformTitle("game2", "Game Two", null, null, "v1", [], null));
        _platform.OnGroupsOf = t => t.Id == "game2" ? throw new HttpRequestException("api down") : [currentGroup];

        var result = await Tidied();
        Assert.Equal(0, result.Freed);
        Assert.True(Cached("/Builds/Org/o-2/pc1/default/Chunks/pc.chunk"));
    }

    [Fact]
    public async Task Sync_reconciles_completed_last_job_before_JobFinished_event_fires()
    {
        var jobs = _app.Service<PrefillStore>();
        var store = _app.Service<PlatformStore>();
        var queue = new StoreBackedQueue(jobs);
        var loader = new PlatformLoader(
            [_platform], store, _app.Service<PlanHistory>(), _app.Service<Gamestash.Data.Db>(),
            _app.Service<CacheStore>(), queue, TimeProvider.System,
            _app.Service<Microsoft.Extensions.Logging.ILogger<PlatformLoader>>());
        var watcher = new PlatformWatcher(
            loader, store, jobs, queue, TimeProvider.System,
            _app.Service<Microsoft.Extensions.Logging.ILogger<PlatformWatcher>>());

        // 1. Auto mode: v1 completes in PrefillStore before JobFinished event runs, then v2 appears.
        await watcher.SyncAsync(_platform, CancellationToken.None);
        store.SetFollow("wargaming", "game1", true);
        await watcher.SyncAsync(_platform, CancellationToken.None);

        var job1 = Assert.Single(queue.Enqueued);
        Assert.Equal("install", jobs.Get(job1)!.Reason);
        Assert.Null(store.Game("wargaming", "game1")!.Loaded);

        // Simulate PrefillEngine.CompleteJobLocked completing job1 in SQLite before AnnounceCompleted invokes JobFinished.
        Assert.Equal(JobStates.Done, jobs.Complete(job1));

        _platform.Version = "v2";
        _platform.Files = [new(FakePlatform.Host, "/file/3000", 3000), new(FakePlatform.Host, "/file/4000", 4000)];
        await watcher.SyncAsync(_platform, CancellationToken.None);

        Assert.Equal(2, queue.Enqueued.Count);
        var job2 = queue.Enqueued[1];
        Assert.Equal("update", jobs.Get(job2)!.Reason);
        Assert.Equal("v1", store.Game("wargaming", "game1")!.Loaded);

        // Late JobFinished for job1 must be idempotent and never overwrite Loaded to "v2".
        queue.FireFinished(new FinishedJob(job1, "wargaming", "game1", JobStates.Done, "install", 0));
        Assert.Equal("v1", store.Game("wargaming", "game1")!.Loaded);

        // 2. Ask mode: job2 completes in PrefillStore before JobFinished event runs, then v3 appears.
        Assert.Equal(JobStates.Done, jobs.Complete(job2));
        store.SetOverride("wargaming", "game1", new PlatformOverride { UpdateMode = Gamestash.Steam.UpdateModes.Ask });
        _platform.Version = "v3";
        _platform.Files = [.. _platform.Files, new(FakePlatform.Host, "/file/5000", 5000)];
        await watcher.SyncAsync(_platform, CancellationToken.None);

        Assert.Equal(2, queue.Enqueued.Count);
        var row = store.Game("wargaming", "game1")!;
        Assert.Equal("v2", row.Loaded);
        Assert.Equal("v3", PlatformStore.PendingOf(row)?.Version);

        queue.FireFinished(new FinishedJob(job2, "wargaming", "game1", JobStates.Done, "update", 0));
        row = store.Game("wargaming", "game1")!;
        Assert.Equal("v2", row.Loaded);
        Assert.Equal("v3", PlatformStore.PendingOf(row)?.Version);
    }

    private sealed class StoreBackedQueue(PrefillStore store) : IPrefillQueue
    {
        public List<long> Enqueued { get; } = [];
        public event Action<FinishedJob>? JobFinished;
        public DateTimeOffset? EstimateFinish(long bytes) => null;
        public int Cancel(string? service, string? gameId) => 0;

        public Task<long> EnqueueAsync(PrefillJob job, CancellationToken ct)
        {
            var id = store.Insert(job);
            Enqueued.Add(id);
            return Task.FromResult(id);
        }

        public void FireFinished(FinishedJob job) => JobFinished?.Invoke(job);
    }
}
