using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Gamestash.Notify;
using Gamestash.Prefill;
using Gamestash.Proxy;

namespace Gamestash.Tests.Prefill;

/// <summary>The engine end to end: jobs loaded through the cache from a fake CDN.</summary>
public sealed class PrefillEngineTests : IAsyncLifetime
{
    private const string Blizzard = "level3.blizzard.com";
    // a host on no list, cached by choice: its cache key is the host, whichever way the proxy keys listed platforms
    private const string Host = "dl.example-cdn.test";
    private const string SteamHost = "cache1-fra1.steamcontent.com";
    private const string SteamAgent = "Valve/Steam HTTP Client 1.0";
    private FakeCdn _cdn = null!;
    private PrefillApp _app = null!;

    public async Task InitializeAsync()
    {
        SliceFetcher.Stall = TimeSpan.FromSeconds(5);
        _cdn = await FakeCdn.StartAsync();
        _app = new PrefillApp(_cdn.Port);
        _app.Unleash();
        await _app.CacheUnknown(Host);
    }

    public async Task DisposeAsync()
    {
        _app.Dispose();
        await _cdn.DisposeAsync();
    }

    private static PrefillJob Job(string title, int priority, params (string Path, long Size)[] files) => GameJob("wow", title, priority, files);

    private static PrefillJob GameJob(string game, string title, int priority, params (string Path, long Size)[] files) =>
        new("other", Host, game, title, PrefillReason.Update, priority, null, [], files.Select(f => new PrefillItem(Host, f.Path, f.Size)).ToList());

    private Task<long> Enqueue(PrefillJob job) => _app.Service<IPrefillQueue>().EnqueueAsync(job, CancellationToken.None);

    [Fact]
    public async Task A_job_is_loaded_through_the_cache_and_PCs_then_get_it_from_there()
    {
        const int big = 2_600_000; // three slices
        var id = await Enqueue(Job("World of Warcraft 11.1", 0, ($"/file/{big}", big), ("/file/5000", 5000)));
        var job = await _app.WaitFor(id, j => j.State == JobStates.Done);
        Assert.Equal(2, job.ItemsDone);
        Assert.Equal(big + 5000, job.BytesDone);
        Assert.Equal(big + 5000, job.BytesFetched);
        Assert.Equal(3, _cdn.Requests[$"/file/{big}"]);
        // shown live, but not counted as a PC's download in the statistics
        Assert.Equal((0L, 0L), _app.Service<Traffic>().Totals());

        // the PC's download now comes from the cache, byte for byte, without asking the CDN again
        var pc = await _app.Get(Host, $"/file/{big}");
        Assert.Equal(FakeCdn.Content(0, big), pc.Body);
        Assert.Equal(3, _cdn.Requests[$"/file/{big}"]);
        Assert.Equal((big, 0L), _app.Service<Traffic>().Totals());
        var notice = Assert.Single(_app.Notices.All);
        Assert.Equal(NoticeKind.UpdateCached, notice.Kind);
        Assert.Contains("World of Warcraft 11.1", notice.Title);
    }

    [Fact]
    public async Task What_is_cached_already_is_skipped()
    {
        await _app.Get(Host, "/file/3000000");
        Assert.Equal(3, _cdn.Requests["/file/3000000"]);

        _app.Service<GameMode>().Set("test", "Test", true, null, null); // hold the engine to look at the queued job
        var id = await Enqueue(Job("Patch", 0, ("/file/3000000", 3_000_000), ("/file/1000", 1000)));
        var queued = _app.Service<PrefillStore>().Get(id)!;
        Assert.Equal(3_001_000, queued.BytesTotal);
        Assert.Equal(1000, queued.BytesNeeded);

        _app.Service<GameMode>().Clear();
        var job = await _app.WaitFor(id, j => j.State == JobStates.Done);
        Assert.Equal(1000, job.BytesFetched);
        Assert.Equal(3, _cdn.Requests["/file/3000000"]);
        Assert.Equal(1, _cdn.Requests["/file/1000"]);
    }

    [Fact]
    public async Task Steam_chunks_land_under_the_key_Steam_clients_use()
    {
        // (the fake CDN takes sizes from the path, so no real /depot/…/chunk/… path here)
        var job = new PrefillJob("steam", "steam", "730", "Counter-Strike 2", PrefillReason.Update, 10, null,
            [new("User-Agent", SteamAgent)], [new PrefillItem(SteamHost, "/file/700000", 700_000)]);
        var id = await Enqueue(job);
        await _app.WaitFor(id, j => j.State == JobStates.Done);

        // another Steam host, same path: one cache entry for all of Steam, as with LanCache
        var pc = await _app.Get("cache9-ams1.steamcontent.com", "/file/700000", SteamAgent);
        Assert.Equal(200, pc.Status);
        Assert.Equal(1, _cdn.Requests["/file/700000"]);
    }

    [Fact]
    public async Task Replaced_slices_are_fetched_again_before_a_Steam_chunk_is_done()
    {
        const int size = CacheStore.SliceSize + 288;
        const string path = "/file/1048864";
        // A different CDN node serves the tail with a new validator. Committing it
        // replaces the cache object and discards the first slice.
        _cdn.CustomHandler = ctx =>
        {
            ctx.Response.Headers.ETag = _cdn.Requests[path] == 1 ? "\"old\"" : "\"new\"";
            return Task.FromResult(false);
        };
        var id = await Enqueue(new PrefillJob("steam", "steam", "730", "Test", PrefillReason.Install, 0, null,
            [new("User-Agent", SteamAgent)], [new PrefillItem(SteamHost, path, size)]));
        var job = await _app.WaitFor(id, j => !JobStates.Open(j.State));
        Assert.Equal(JobStates.Done, job.State);
        Assert.Equal(size, job.BytesDone);
        var cache = _app.Service<CacheStore>();
        var obj = cache.Find("steam", path)!;
        Assert.NotNull(cache.FindSlice(obj.Id, 0));
        Assert.NotNull(cache.FindSlice(obj.Id, 1));
        Assert.Equal(3, _cdn.Requests[path]);
    }

    [Fact]
    public async Task Steam_chunks_slightly_over_1_MiB_without_ranges_succeed_in_prefill_and_serve_PCs_from_cache()
    {
        const int chunkA = 1_061_168;
        const int chunkB = 1_048_864;
        const int total = chunkA + chunkB;
        var job = new PrefillJob("steam", "steam", "730", "Counter-Strike 2", PrefillReason.Update, 10, null,
            [new("User-Agent", SteamAgent)],
            [
                new PrefillItem(SteamHost, $"/norange/{chunkA}", chunkA),
                new PrefillItem(SteamHost, $"/norange/{chunkB}", chunkB),
            ]);
        var id = await Enqueue(job);
        var done = await _app.WaitFor(id, j => !JobStates.Open(j.State));
        Assert.Equal(JobStates.Done, done.State);
        Assert.Equal(2, done.ItemsDone);
        Assert.Equal(0, done.ItemsFailed);
        Assert.Equal(total, done.BytesDone);
        Assert.Equal(total, done.BytesFetched);
        Assert.Equal(total, _app.Service<CacheStore>().UsedBytes);
        Assert.Equal(1, _cdn.Requests[$"/norange/{chunkA}"]);
        Assert.Equal(1, _cdn.Requests[$"/norange/{chunkB}"]);
        Assert.Equal((0L, 0L), _app.Service<Traffic>().Totals());

        // PC downloads from another Steam CDN host hit cache with 0 extra upstream requests
        var pcA = await _app.Get("cache9-ams1.steamcontent.com", $"/norange/{chunkA}", SteamAgent);
        var pcB = await _app.Get("cache9-ams1.steamcontent.com", $"/norange/{chunkB}", SteamAgent);
        Assert.Equal(200, pcA.Status);
        Assert.Equal(200, pcB.Status);
        Assert.Equal(FakeCdn.Content(0, chunkA), pcA.Body);
        Assert.Equal(FakeCdn.Content(0, chunkB), pcB.Body);
        Assert.Equal(1, _cdn.Requests[$"/norange/{chunkA}"]);
        Assert.Equal(1, _cdn.Requests[$"/norange/{chunkB}"]);
        Assert.Equal(((long)total, 0L), _app.Service<Traffic>().Totals());
    }

    [Fact]
    public async Task Oversized_and_unknown_length_no_range_files_still_fail_as_uncacheable_in_prefill()
    {
        var id = await Enqueue(Job("Uncacheable", 0, ("/norange/17000000", 17_000_000), ("/norange-unknown/1500000", 1_500_000)));
        var done = await _app.WaitFor(id, j => !JobStates.Open(j.State));
        Assert.Equal(JobStates.Failed, done.State);
        Assert.Equal(0, done.ItemsDone);
        Assert.Equal(2, done.ItemsFailed);
        Assert.Equal(0, _app.Service<CacheStore>().UsedBytes);
    }

    [Fact]
    public async Task A_Steam_sized_job_of_100000_files_is_queued_in_seconds()
    {
        _app.Service<GameMode>().Set("test", "Test", true, null, null);
        var items = Enumerable.Range(0, 100_000).Select(i => new PrefillItem(Host, $"/depot/1/chunk/{i:x40}", 900_000)).ToList();
        var watch = Stopwatch.StartNew();
        var id = await Enqueue(new PrefillJob("other", Host, "1", "Big", PrefillReason.Update, 0, null, [], items));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"took {watch.Elapsed}");
        var job = _app.Service<PrefillStore>().Get(id)!;
        Assert.Equal(100_000, job.ItemsTotal);
        Assert.Equal(90_000_000_000, job.BytesNeeded);
        Assert.Equal(64, _app.Service<PrefillStore>().NextItems(id, 0, 64).Count);
    }

    [Fact]
    public async Task Higher_priority_runs_first_then_first_come_first_served()
    {
        var store = _app.Service<PrefillStore>();
        _app.Service<GameMode>().Set("test", "Test", true, null, null);
        var a = await Enqueue(GameJob("a", "A", 0, ("/file/100", 100)));
        var b = await Enqueue(GameJob("b", "B", 5, ("/file/200", 200)));
        var c = await Enqueue(GameJob("c", "C", 0, ("/file/300", 300)));
        Assert.Equal([b, a, c], store.Open().Select(j => j.Id));

        Assert.True(store.Top(c));
        Assert.Equal([c, b, a], store.Open().Select(j => j.Id));
        Assert.False(store.Top(c)); // already on top

        // the same files for the same game again: the open job, not a second one
        Assert.Equal(a, await Enqueue(GameJob("a", "A", 0, ("/file/100", 100))));
    }

    [Fact]
    public async Task The_queue_can_be_put_in_any_order()
    {
        var store = _app.Service<PrefillStore>();
        _app.Service<GameMode>().Set("test", "Test", true, null, null);
        var a = await Enqueue(GameJob("a", "A", 0, ("/file/100", 100)));
        var b = await Enqueue(GameJob("b", "B", 50, ("/file/200", 200)));
        var c = await Enqueue(GameJob("c", "C", 0, ("/file/300", 300)));
        var d = await Enqueue(GameJob("d", "D", 0, ("/file/400", 400)));
        Assert.Equal([b, a, c, d], store.Open().Select(j => j.Id));

        var admin = await _app.Admin();
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await admin.PutAsJsonAsync("/api/prefill/order", new { ids = new[] { c, a, d, b } })).StatusCode);
        Assert.Equal([c, a, d, b], store.Open().Select(j => j.Id));
        // the lowest keeps its priority: a job queued later with the usual priority lands after it
        Assert.Equal(0, store.Get(b)!.Priority);

        // a job the page didn't know yet keeps a place after the listed ones
        var e = await Enqueue(GameJob("e", "E", -5, ("/file/500", 500)));
        store.Reorder([d, c]);
        Assert.Equal([d, c, a, b, e], store.Open().Select(j => j.Id));
    }

    [Fact]
    public async Task A_new_plan_for_a_game_replaces_its_open_job()
    {
        var store = _app.Service<PrefillStore>();
        _app.Service<GameMode>().Set("test", "Test", true, null, null);
        var old = await Enqueue(GameJob("g", "Game 1.0", 0, ("/file/100", 100), ("/file/150", 150)));
        var other = await Enqueue(GameJob("h", "Other", 0, ("/file/200", 200)));
        // the old job got one file through and was paused
        var first = store.NextItems(old, 0, 1)[0];
        store.FinishItem(first, true, first.Size, first.Size, 200);
        store.Pause(old);

        var next = await Enqueue(GameJob("g", "Game 1.1", 0, ("/file/160", 160)));
        Assert.Equal([other, next], store.Open().Select(j => j.Id));
        // not a cancelled download in the list: the old job is gone, what it loaded counts for the new one
        Assert.Null(store.Get(old));
        var job = store.Get(next)!;
        Assert.Equal(JobStates.Paused, job.State);
        Assert.Equal((2, 1, 260L, 100L, 100L), (job.ItemsTotal, job.ItemsDone, job.BytesTotal, job.BytesDone, job.BytesFetched));
        Assert.Single(store.NextItems(next, 0, 10));

        // the same plan once more changes nothing
        Assert.Equal(next, await Enqueue(GameJob("g", "Game 1.1", 0, ("/file/160", 160))));
    }

    [Fact]
    public async Task Cancel_stops_the_jobs_of_a_game_a_platform_or_all()
    {
        var store = _app.Service<PrefillStore>();
        var queue = _app.Service<IPrefillQueue>();
        _app.Service<GameMode>().Set("test", "Test", true, null, null);
        var g = await Enqueue(GameJob("g", "G", 0, ("/file/100", 100)));
        var h = await Enqueue(GameJob("h", "H", 0, ("/file/200", 200)));
        var i = await Enqueue(GameJob("i", "I", 0, ("/file/300", 300)));

        Assert.Equal(1, queue.Cancel("other", "g"));
        Assert.Equal(JobStates.Cancelled, store.Get(g)!.State);
        Assert.Equal(0, queue.Cancel("steam", null));
        Assert.Equal([h, i], store.Open().Select(j => j.Id));
        Assert.Equal(2, queue.Cancel(null, null));
        Assert.Empty(store.Open());
    }

    [Fact]
    public async Task Paused_jobs_wait_and_continue_when_resumed()
    {
        var admin = await _app.Admin();
        _app.Service<GameMode>().Set("test", "Test", true, null, null);
        var id = await Enqueue(Job("Later", 0, ("/file/4000", 4000)));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Post($"/api/prefill/jobs/{id}/pause")).StatusCode);
        _app.Service<GameMode>().Clear();

        await Task.Delay(2500);
        Assert.False(_cdn.Requests.ContainsKey("/file/4000"));
        var list = await (await admin.GetAsync("/api/prefill")).Json();
        var view = list.GetProperty("jobs")[0];
        Assert.Equal("paused", view.GetProperty("state").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, view.GetProperty("eta").ValueKind);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Post($"/api/prefill/jobs/{id}/resume")).StatusCode);
        await _app.WaitFor(id, j => j.State == JobStates.Done);
        Assert.Equal(1, _cdn.Requests["/file/4000"]);
    }

    [Fact]
    public async Task Cancelled_jobs_stop_and_drop_their_file_list()
    {
        var admin = await _app.Admin();
        _app.Service<GameMode>().Set("test", "Test", true, null, null);
        var id = await Enqueue(Job("Nope", 0, ("/file/4100", 4100), ("/file/4200", 4200)));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/prefill/jobs/{id}")).StatusCode);
        Assert.Equal(JobStates.Cancelled, _app.Service<PrefillStore>().Get(id)!.State);
        Assert.Empty(_app.Service<PrefillStore>().NextItems(id, 0, 10));
        // once more: now it leaves the list
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/prefill/jobs/{id}")).StatusCode);
        Assert.Null(_app.Service<PrefillStore>().Get(id));
    }

    [Fact]
    public async Task Missing_files_fail_without_stopping_the_rest()
    {
        var id = await Enqueue(Job("Half", 0, ("/missing", 10), ("/file/900", 900)));
        var job = await _app.WaitFor(id, j => !JobStates.Open(j.State));
        Assert.Equal(JobStates.Done, job.State);
        Assert.Equal(1, job.ItemsDone);
        Assert.Equal(1, job.ItemsFailed);
    }

    [Fact]
    public async Task A_PC_is_not_slowed_down_by_a_throttled_prefill_of_the_same_slice()
    {
        // prefill at 0.5 Mbit/s: one slice of 1 MiB would take 16 seconds
        _app.Unleash(outside: Modes.Limited, mbit: 0.5);
        var id = await Enqueue(Job("Slow", 0, ("/file/1048576", 1_048_576)));
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!_cdn.Requests.ContainsKey("/file/1048576") && DateTime.UtcNow < until) await Task.Delay(50);
        await Task.Delay(500);
        Assert.Equal(JobStates.Running, _app.Service<PrefillStore>().Get(id)!.State);

        var watch = Stopwatch.StartNew();
        var pc = await _app.Get(Host, "/file/1048576");
        watch.Stop();
        Assert.Equal(FakeCdn.Content(0, 1_048_576), pc.Body);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"the PC waited {watch.Elapsed}");
        // one download for both
        Assert.Equal(1, _cdn.Requests["/file/1048576"]);
        await _app.WaitFor(id, j => j.State == JobStates.Done);
    }

    [Fact]
    public async Task The_rate_limit_holds_prefill_back()
    {
        // 4 Mbit/s = 500 kB/s: 2 MiB need about four seconds (less the first quarter second of budget)
        _app.Unleash(outside: Modes.Limited, mbit: 4);
        var watch = Stopwatch.StartNew();
        var id = await Enqueue(Job("Capped", 0, ("/file/2097152", 2_097_152)));
        await _app.WaitFor(id, j => j.State == JobStates.Done, 30);
        Assert.True(watch.Elapsed > TimeSpan.FromSeconds(3), $"took only {watch.Elapsed}");
    }

    [Fact]
    public async Task Game_mode_and_closed_windows_pause_everything()
    {
        var engine = _app.Service<PrefillEngine>();
        _app.Service<GameMode>().Report("steam:765611", true, "spielt Counter-Strike 2");
        var id = await Enqueue(Job("Wait", 0, ("/file/4300", 4300)));
        await Task.Delay(1500);
        Assert.Equal("game_mode", engine.Current.Reason);
        Assert.False(_cdn.Requests.ContainsKey("/file/4300"));

        // the window closes first: ending game mode wakes the engine, which would otherwise load the file in between
        _app.Unleash(outside: Modes.Off);
        _app.Service<GameMode>().Report("steam:765611", false, null);
        await Task.Delay(1500);
        Assert.Equal("window", engine.Current.Reason);
        Assert.False(_cdn.Requests.ContainsKey("/file/4300"));

        _app.Unleash();
        await _app.WaitFor(id, j => j.State == JobStates.Done);
    }

    [Fact]
    public async Task Jobs_survive_a_restart_and_continue()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        _app.Dispose();
        _app = new PrefillApp(_cdn.Port, dir);
        _app.Unleash();
        await _app.CacheUnknown(Host);
        _app.Service<GameMode>().Set("test", "Test", true, null, null);
        var id = await Enqueue(Job("Across restarts", 0, ("/file/4400", 4400), ("/file/4500", 4500)));
        _app.Dispose();

        _app = new PrefillApp(_cdn.Port, dir);
        Assert.True(_app.Service<GameMode>().Active); // game mode is kept as well
        Assert.Equal(JobStates.Waiting, _app.Service<PrefillStore>().Get(id)!.State);
        _app.Service<GameMode>().Clear();
        var job = await _app.WaitFor(id, j => j.State == JobStates.Done);
        Assert.Equal(2, job.ItemsDone);
        PrefillApp.TryDelete(dir);
    }

    [Fact]
    public async Task Manual_jobs_take_urls_on_cached_domains_only()
    {
        var admin = await _app.Admin();
        Assert.Equal("prefill_host_unknown", await (await admin.Post("/api/prefill/manual", new { urls = "http://example.org/a.bin" })).Error(HttpStatusCode.BadRequest));
        Assert.Equal("prefill_url_invalid", await (await admin.Post("/api/prefill/manual", new { urls = "ftp://level3.blizzard.com/x" })).Error(HttpStatusCode.BadRequest));
        Assert.Equal("prefill_urls_empty", await (await admin.Post("/api/prefill/manual", new { urls = "  " })).Error(HttpStatusCode.BadRequest));

        var r = await (await admin.Post("/api/prefill/manual", new { title = "Test", urls = $"http://{Blizzard}/file/2200000\nhttp://{Blizzard}/file/10" })).Json();
        var id = r.GetProperty("id").GetInt64();
        var job = await _app.WaitFor(id, j => j.State == JobStates.Done);
        // sizes were unknown when queued; the server told them
        Assert.Equal(2_200_010, job.BytesTotal);
        Assert.Equal(2_200_010, job.BytesDone);
        Assert.Equal(NoticeKind.DownloadFinished, Assert.Single(_app.Notices.All).Kind);
    }

    [Fact]
    public async Task Paused_jobs_have_no_finish_time_and_the_others_queue_up()
    {
        _app.Unleash(outside: Modes.Limited, mbit: 8); // 1 MB/s while the line speed is not known yet
        var engine = _app.Service<PrefillEngine>();
        var now = DateTimeOffset.UtcNow;
        var jobs = new List<JobRow>
        {
            new() { Id = 1, State = JobStates.Running, BytesNeeded = 10_000_000 },
            new() { Id = 2, State = JobStates.Paused, BytesNeeded = 50_000_000 },
            new() { Id = 3, State = JobStates.Waiting, BytesNeeded = 20_000_000 },
        };
        var f = engine.Finishes(jobs);
        Assert.InRange((f[1]!.Value - now).TotalSeconds, 9, 12);
        Assert.Null(f[2]);
        Assert.InRange((f[3]!.Value - now).TotalSeconds, 29, 32);
    }
}
