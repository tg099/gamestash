using System.Collections.Concurrent;
using System.Net;
using Gamestash.Data;
using Gamestash.Manage;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gamestash.Tests.Prefill;

/// <summary>
/// Regression tests for prefill resilience: DiskGate isolation, GameMode concurrency &amp; startup grace,
/// PrefillStore batching &amp; duplicate normalization, CacheStore.LimitBytes gating, per-service offline backoff,
/// retry-starvation, ICdnHostPool failover, SignedUrl.Host + 403-race + multi-slice re-signing, and FinishedJob.ItemsFailed.
/// </summary>
public sealed class PrefillResilienceTests
{
    private const string Host = "dl.example-cdn.test";

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>Minimal local HTTP server where each test controls responses by Host + Path + Query.</summary>
    private sealed class CustomCdn : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public int Port { get; }

        private CustomCdn(WebApplication app, int port)
        {
            _app = app;
            Port = port;
        }

        public static async Task<CustomCdn> StartAsync(Func<HttpContext, Task> handler)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            app.Run(ctx => handler(ctx));
            await app.StartAsync();
            return new CustomCdn(app, new Uri(app.Urls.First()).Port);
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    [Fact]
    public async Task DiskGate_ignores_prefill_traffic_and_blocks_only_on_PC_traffic()
    {
        await using var cdn = await FakeCdn.StartAsync();
        using var app = new PrefillApp(cdn.Port);
        app.Unleash();

        var traffic = app.Service<Traffic>();
        var gate = app.Service<DiskGate>();

        using (var prefillScope = traffic.Begin(PrefillEngine.Client, "steam", "cache.steamcontent.com", "/depot/730/chunk/1", daily: false))
        {
            prefillScope.Miss(20_000_000);
            await Task.Delay(1300);
            Assert.True(traffic.Current.ServedSpeed > DiskGate.BusyBytesPerSecond);
            Assert.False(gate.Busy);
        }

        using (var pcScope = traffic.Begin("192.168.1.50", "steam", "cache.steamcontent.com", "/depot/730/chunk/2"))
        {
            pcScope.Hit(20_000_000);
            await Task.Delay(1300);
            Assert.True(gate.Busy);
        }
    }

    [Fact]
    public async Task GameMode_concurrent_expiry_never_removes_reactivated_source_and_steam_persisted_source_expires()
    {
        await using var cdn = await FakeCdn.StartAsync();
        using var app = new PrefillApp(cdn.Port);
        var settings = app.Service<Settings>();
        var clock = new ManualTime(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

        // Persisted ephemeral steam:* entry gets a startup grace window and expires automatically if Steam never reconnects
        using (var c = app.Service<Db>().Open())
            Dapper.SqlMapper.Execute(c,
                "INSERT INTO settings (key, value) VALUES ('prefill.game_mode', @v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                new { v = """[{"id":"steam:42","label":"Steam","reason":"CS2","since":1700000000,"until":null,"game_id":"730"}]""" });

        var gm = new GameMode(settings, clock);
        var restored = Assert.Single(gm.Sources);
        Assert.Equal("steam:42", restored.Id);
        Assert.NotNull(restored.Until);

        clock.Advance(GameMode.StartupSteamGrace + TimeSpan.FromSeconds(5));
        Assert.False(gm.Active);
        Assert.Empty(gm.Sources);

        // Concurrent expiry reads + reactivation writes must never wipe a newly extended entry
        gm.Set("user:1", "Alex", true, "Playing", TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(10)); // now expired
        var tasks = new List<Task>();
        for (var i = 0; i < 16; i++)
            tasks.Add(Task.Run(() => _ = gm.Sources));
        var reactivated = Task.Run(() => gm.Set("user:1", "Alex", true, "Playing again", TimeSpan.FromMinutes(30)));
        await Task.WhenAll([.. tasks, reactivated]);
        // Re-set deterministically after expiry readers may have run before reactivated
        gm.Set("user:1", "Alex", true, "Final", TimeSpan.FromMinutes(30));
        var sources = gm.Sources;
        var active = Assert.Single(sources);
        Assert.Equal("Final", active.Reason);
    }

    [Fact]
    public async Task PrefillStore_batches_insert_and_cancel_and_deduplicates_FindOpenDuplicate_by_normalized_uri()
    {
        await using var cdn = await FakeCdn.StartAsync();
        using var app = new PrefillApp(cdn.Port);
        app.Service<GameMode>().Set("test", "Test", true, null, null);
        var store = app.Service<PrefillStore>();

        // > 2 * BatchSize items, plus duplicate URIs with different query strings and missing leading '/'
        const int unique = PrefillStore.BatchSize * 2 + 500;
        var items = new List<PrefillItem>(unique + 2);
        for (var i = 0; i < unique; i++)
            items.Add(new PrefillItem(Host, $"/chunk/{i}?sig=old", 1000));
        items.Add(new PrefillItem(Host, "chunk/0?sig=other", 9999)); // duplicate of /chunk/0 after normalization
        items.Add(new PrefillItem(Host, "/chunk/1?sig=other", 8888)); // duplicate of /chunk/1

        var job = new PrefillJob("other", Host, "big", "Big Game", PrefillReason.Install, 0, null, [], items);
        var id = store.Insert(job);
        var stored = store.Get(id)!;
        Assert.Equal(JobStates.Waiting, stored.State);
        Assert.Equal(unique, stored.ItemsTotal);
        Assert.Equal(unique * 1000L, stored.BytesTotal);

        // FindOpenDuplicate must match even when queued with different query params and missing leading '/'
        var sameDifferentQuery = job with
        {
            Items = Enumerable.Range(0, unique)
                .Select(i => new PrefillItem(Host, $"chunk/{i}?sig=fresh", 1000))
                .Append(new PrefillItem(Host, "/chunk/0?sig=dup", 5555))
                .ToList(),
        };
        Assert.Equal(id, store.FindOpenDuplicate(sameDifferentQuery));

        Assert.True(store.Cancel(id));
        Assert.Equal(JobStates.Cancelled, store.Get(id)!.State);
        Assert.Equal(0, store.Pending(id));
    }

    [Fact]
    public async Task PrefillEngine_pauses_with_storage_when_cache_LimitBytes_is_zero()
    {
        await using var cdn = await FakeCdn.StartAsync();
        using var app = new PrefillApp(cdn.Port);
        app.Unleash();
        await app.CacheUnknown(Host);

        var cache = app.Service<CacheStore>();
        // < 5 % free space on disk -> LimitBytes == 0
        cache.DiskInfo = () => (10_000_000_000, 100_000_000);
        Assert.Equal(0, cache.LimitBytes);

        var id = await app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("other", Host, "g1", "No Space", PrefillReason.Install, 0, null, [], [new PrefillItem(Host, "/file/4096", 4096)]),
            CancellationToken.None);

        await Task.Delay(1500);
        Assert.Equal("storage", app.Service<PrefillEngine>().Current.Reason);
        Assert.False(cdn.Requests.ContainsKey("/file/4096"));

        // Free space returns -> prefill resumes and completes
        cache.DiskInfo = () => (100_000_000_000, 50_000_000_000);
        var done = await app.WaitFor(id, j => j.State == JobStates.Done);
        Assert.Equal(1, done.ItemsDone);
    }

    private sealed class AlwaysFailSigner(string service) : IUrlSigner
    {
        public string Service => service;
        public Task<IReadOnlyDictionary<string, string>> SignAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct) =>
            throw new IOException("signer unreachable");
    }

    [Fact]
    public async Task PrefillEngine_isolates_service_offline_backoff_so_other_platforms_continue()
    {
        await using var cdn = await FakeCdn.StartAsync();
        using var app = new PrefillApp(cdn.Port, extra: s => s.AddSingleton<IUrlSigner>(new AlwaysFailSigner("broken-svc")));
        app.Unleash();
        await app.CacheUnknown(Host);

        var queue = app.Service<IPrefillQueue>();
        // Queue 6 failing items on broken-svc (triggers service offline backoff after 4 retries)
        var brokenItems = Enumerable.Range(1, 6).Select(i => new PrefillItem(Host, $"/file/{1000 + i}", 1000 + i)).ToList();
        var brokenId = await queue.EnqueueAsync(
            new PrefillJob("broken-svc", "broken-svc", "123", "Broken Svc", PrefillReason.Install, 10, null, [], brokenItems),
            CancellationToken.None);

        // Wait until broken-svc enters offline backoff
        await Task.Delay(2500);

        // Another service ("other") must still run and finish immediately despite broken-svc being offline
        var healthyId = await queue.EnqueueAsync(
            new PrefillJob("other", Host, "ok", "Healthy Game", PrefillReason.Install, 0, null, [], [new PrefillItem(Host, "/file/5000", 5000)]),
            CancellationToken.None);
        var done = await app.WaitFor(healthyId, j => j.State == JobStates.Done, 15);
        Assert.Equal(1, done.ItemsDone);

        // Cancelling the broken job clears broken-svc's offline state cleanly
        Assert.Equal(1, queue.Cancel("broken-svc", "123"));
        Assert.Equal(JobStates.Cancelled, app.Service<PrefillStore>().Get(brokenId)!.State);
        Assert.Equal("idle", app.Service<PrefillEngine>().Current.Reason);
    }

    private sealed class FailOnceSigner(string service) : IUrlSigner
    {
        public string Service => service;
        private int _calls;
        public Task<IReadOnlyDictionary<string, string>> SignAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == 1) throw new IOException("transient signer blip");
            return Task.FromResult<IReadOnlyDictionary<string, string>>(uris.ToDictionary(u => u, u => u));
        }
    }

    [Fact]
    public async Task Priority_job_in_retry_backoff_does_not_starve_normal_runnable_job()
    {
        await using var cdn = await FakeCdn.StartAsync();
        using var app = new PrefillApp(cdn.Port, extra: s => s.AddSingleton<IUrlSigner>(new FailOnceSigner("priority-svc")));
        // Priority Purchase gets Full; normal Update gets Limited (lower strictness)
        app.Service<PrefillSettingsStore>().Save(new PrefillSettings([], Modes.Limited, 50, LatencyControl: false, LiveFirst: false,
            Priority: new PriorityRules(Purchase: true)));
        await app.CacheUnknown(Host);

        var queue = app.Service<IPrefillQueue>();
        // Priority purchase fails once and enters 30s _retryAt backoff
        await queue.EnqueueAsync(
            new PrefillJob("priority-svc", "priority-svc", "p1", "Priority Backoff", PrefillReason.Purchase, 10, null, [], [new PrefillItem(Host, "/file/2000", 2000)]),
            CancellationToken.None);
        var normalId = await queue.EnqueueAsync(
            new PrefillJob("other", Host, "u1", "Normal Update", PrefillReason.Update, 0, null, [], [new PrefillItem(Host, "/file/3000", 3000)]),
            CancellationToken.None);

        // Normal job must finish in a few seconds instead of waiting 30s for the priority job's retry backoff
        var done = await app.WaitFor(normalId, j => j.State == JobStates.Done, 10);
        Assert.Equal(1, done.ItemsDone);
    }

    private sealed class TestHostPool(string service, params string[] hosts) : ICdnHostPool
    {
        public string Service => service;
        public ConcurrentQueue<(string Host, int? Status)> Failures { get; } = new();

        public string? PickHost(string gameId, string defaultHost, IReadOnlySet<string> failedHosts) =>
            hosts.FirstOrDefault(h => !failedHosts.Contains(h));

        public void ReportFailure(string host, int? statusCode) => Failures.Enqueue((host, statusCode));
    }

    [Fact]
    public async Task CdnHostPool_fails_over_on_404_and_502_and_preserves_cache_key()
    {
        var seenHosts = new ConcurrentQueue<string>();
        await using var cdn = await CustomCdn.StartAsync(async ctx =>
        {
            var host = ctx.Request.Host.Host;
            seenHosts.Enqueue(host);
            if (host == "bad404.cdn.test") { ctx.Response.StatusCode = 404; return; }
            if (host == "bad502.cdn.test") { ctx.Response.StatusCode = 502; return; }
            var data = FakeCdn.Content(0, 4096);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength = data.Length;
            await ctx.Response.Body.WriteAsync(data);
        });

        var pool = new TestHostPool("other", "bad404.cdn.test", "bad502.cdn.test", "good.cdn.test");
        using var app = new PrefillApp(cdn.Port, extra: s => s.AddSingleton<ICdnHostPool>(pool));
        app.Unleash();
        await app.CacheUnknown(Host);

        var finishedEvent = new TaskCompletionSource<FinishedJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = app.Service<IPrefillQueue>();
        queue.JobFinished += f => { if (f.Service == "other" && f.GameId == "g1") finishedEvent.TrySetResult(f); };

        var id = await queue.EnqueueAsync(
            new PrefillJob("other", Host, "g1", "Failover Test", PrefillReason.Install, 0, null, [],
                [new PrefillItem("bad404.cdn.test", "/chunk/failover", 4096)]),
            CancellationToken.None);

        var done = await app.WaitFor(id, j => !JobStates.Open(j.State));
        Assert.Equal(JobStates.Done, done.State);
        Assert.Equal(1, done.ItemsDone);
        Assert.Equal(0, done.ItemsFailed);
        var evt = await finishedEvent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, evt.ItemsFailed);
        Assert.Contains(pool.Failures, f => f.Host == "bad404.cdn.test" && f.Status == 404);
        Assert.Contains(pool.Failures, f => f.Host == "bad502.cdn.test" && f.Status == 502);
        Assert.Contains("good.cdn.test", seenHosts);

        // PC requesting via the original host hits cache with 0 extra upstream requests
        var before = seenHosts.Count;
        var pc = await app.Get(Host, "/chunk/failover");
        Assert.Equal(200, pc.Status);
        Assert.Equal(FakeCdn.Content(0, 4096), pc.Body);
        Assert.Equal(before, seenHosts.Count);
    }

    private sealed class HostAndRaceSigner(string service, string signedHost, int expireEveryNRequests = 0) : IUrlSigner
    {
        public string Service => service;
        private int _batch;
        public int SignCalls => Volatile.Read(ref _batch);
        public ConcurrentQueue<(string Host, int? Status)> HostFailures { get; } = new();

        public Task<IReadOnlyDictionary<string, string>> SignAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct) =>
            throw new NotSupportedException("PrefillEngine should call SignUrlsAsync");

        public Task<IReadOnlyDictionary<string, SignedUrl>> SignUrlsAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref _batch);
            var sig = expireEveryNRequests > 0 ? $"v{n}" : (n == 1 ? "expired" : "fresh");
            IReadOnlyDictionary<string, SignedUrl> map = uris.ToDictionary(u => u, u => new SignedUrl($"{u}?sig={sig}", signedHost));
            return Task.FromResult(map);
        }

        public void ReportHostFailure(string host, int? statusCode) => HostFailures.Enqueue((host, statusCode));
    }

    [Fact]
    public async Task SignedUrl_uses_returned_host_prevents_403_batch_wipe_race_and_resigns_across_many_slices()
    {
        var seenHosts = new ConcurrentQueue<string>();
        var currentValidVersion = 1;
        await using var cdn = await CustomCdn.StartAsync(async ctx =>
        {
            seenHosts.Enqueue(ctx.Request.Host.Host);
            var sig = ctx.Request.Query["sig"].ToString();
            var path = ctx.Request.Path.Value!;
            if (path.StartsWith("/race/", StringComparison.Ordinal))
            {
                if (sig != "fresh")
                {
                    await Task.Delay(50); // let multiple workers enter with "expired" concurrently
                    ctx.Response.StatusCode = 403;
                    return;
                }
                var data = FakeCdn.Content(0, 2048);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength = data.Length;
                await ctx.Response.Body.WriteAsync(data);
                return;
            }

            // Multi-slice file: 5 MiB (5 slices); expire the signature after EVERY slice so it must re-sign 4+ times (> MaxResign=3)
            var expectedSig = $"v{Volatile.Read(ref currentValidVersion)}";
            if (sig != expectedSig)
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            const long totalSize = 5L * CacheStore.SliceSize;
            var range = ctx.Request.Headers.Range.ToString();
            var spec = range["bytes=".Length..].Split('-');
            var from = long.Parse(spec[0]);
            var to = Math.Min(long.Parse(spec[1]), totalSize - 1);
            // Expire this version immediately after serving one slice so the next slice must re-sign!
            Interlocked.Increment(ref currentValidVersion);
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{totalSize}";
            ctx.Response.ContentLength = to - from + 1;
            await ctx.Response.Body.WriteAsync(FakeCdn.Content(from, to - from + 1));
        });

        // 1. Test SignedUrl.Host + 403 race protection across 6 concurrent items
        var raceSigner = new HostAndRaceSigner("other", "signed-edge.cdn.test");
        using (var app = new PrefillApp(cdn.Port, extra: s => s.AddSingleton<IUrlSigner>(raceSigner)))
        {
            app.Unleash();
            await app.CacheUnknown(Host);
            var files = Enumerable.Range(1, 6).Select(i => new PrefillItem(Host, $"/race/{i}", 2048)).ToList();
            var id = await app.Service<IPrefillQueue>().EnqueueAsync(
                new PrefillJob("other", Host, "race", "Race Game", PrefillReason.Install, 0, null, [], files),
                CancellationToken.None);
            var done = await app.WaitFor(id, j => !JobStates.Open(j.State));
            Assert.Equal(JobStates.Done, done.State);
            Assert.Equal(6, done.ItemsDone);
            // Must have used the host returned in SignedUrl, not the manifest host
            Assert.All(seenHosts, h => Assert.Equal("signed-edge.cdn.test", h));
            // 403 race must not trigger cascading re-signs: batch 1 (expired) + batch 2 (fresh) = 2 calls
            Assert.Equal(2, raceSigner.SignCalls);
            Assert.Contains(raceSigner.HostFailures, f => f.Host == "signed-edge.cdn.test" && f.Status == 403);
        }

        // 2. Test multi-slice file surviving 4+ expiries (> MaxResign = 3)
        var multiSigner = new HostAndRaceSigner("other", "signed-edge.cdn.test", expireEveryNRequests: 1);
        using (var app = new PrefillApp(cdn.Port, extra: s => s.AddSingleton<IUrlSigner>(multiSigner)))
        {
            app.Unleash();
            await app.CacheUnknown(Host);
            const long totalSize = 5L * CacheStore.SliceSize;
            var id = await app.Service<IPrefillQueue>().EnqueueAsync(
                new PrefillJob("other", Host, "multi", "Multi Slice", PrefillReason.Install, 0, null, [],
                    [new PrefillItem(Host, "/multi/big", totalSize)]),
                CancellationToken.None);
            var done = await app.WaitFor(id, j => !JobStates.Open(j.State), 30);
            Assert.Equal(JobStates.Done, done.State);
            Assert.Equal(1, done.ItemsDone);
            Assert.Equal(0, done.ItemsFailed);
            Assert.True(multiSigner.SignCalls >= 5, $"expected >= 5 sign calls across 5 slices, got {multiSigner.SignCalls}");
        }
    }

    [Fact]
    public async Task FinishedJob_event_reports_exact_ItemsFailed_count()
    {
        await using var cdn = await FakeCdn.StartAsync();
        using var app = new PrefillApp(cdn.Port);
        app.Unleash();
        await app.CacheUnknown(Host);

        var finished = new TaskCompletionSource<FinishedJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = app.Service<IPrefillQueue>();
        queue.JobFinished += f => { if (f.Service == "other" && f.GameId == "partial") finished.TrySetResult(f); };

        var id = await queue.EnqueueAsync(
            new PrefillJob("other", Host, "partial", "Partial Fail", PrefillReason.Update, 0, null, [],
                [new PrefillItem(Host, "/missing", 10), new PrefillItem(Host, "/file/1024", 1024)]),
            CancellationToken.None);

        var done = await app.WaitFor(id, j => !JobStates.Open(j.State));
        Assert.Equal(JobStates.Done, done.State);
        var evt = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, evt.ItemsFailed);
    }

    [Fact]
    public async Task Idle_speed_decay_with_latency_control_does_not_trap_subsequent_job()
    {
        await using var cdn = await FakeCdn.StartAsync();
        using var app = new PrefillApp(cdn.Port);
        // LatencyControl ON, Full mode, no learned Traffic.LineBytesPerSecond
        app.Service<PrefillSettingsStore>().Save(new PrefillSettings([], Modes.Full, null, LatencyControl: true, LiveFirst: false));
        await app.CacheUnknown(Host);

        var queue = app.Service<IPrefillQueue>();
        var first = await queue.EnqueueAsync(
            new PrefillJob("other", Host, "j1", "First", PrefillReason.Install, 0, null, [], [new PrefillItem(Host, "/file/200000", 200_000)]),
            CancellationToken.None);
        await app.WaitFor(first, j => j.State == JobStates.Done);

        // Wait several seconds so _speed decays heavily while idle
        await Task.Delay(4000);

        var second = await queue.EnqueueAsync(
            new PrefillJob("other", Host, "j2", "Second", PrefillReason.Install, 0, null, [], [new PrefillItem(Host, "/file/1048576", 1_048_576)]),
            CancellationToken.None);
        var done = await app.WaitFor(second, j => j.State == JobStates.Done, 15);
        Assert.Equal(1, done.ItemsDone);
        // Rate must never be trapped down at MinRate (32 KiB/s)
        Assert.True(app.Service<PrefillEngine>().Latency.Rate > 1_000_000,
            $"latency rate got trapped at {app.Service<PrefillEngine>().Latency.Rate}");
    }

    private sealed class FailoverSigner(string service, string badHost, string goodHost) : IUrlSigner
    {
        public string Service => service;
        private volatile bool _badReported;
        public int SignCalls;

        public Task<IReadOnlyDictionary<string, string>> SignAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct) =>
            throw new NotSupportedException("PrefillEngine should call SignUrlsAsync");

        public Task<IReadOnlyDictionary<string, SignedUrl>> SignUrlsAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct)
        {
            Interlocked.Increment(ref SignCalls);
            var host = _badReported ? goodHost : badHost;
            IReadOnlyDictionary<string, SignedUrl> map = uris.ToDictionary(u => u, u => new SignedUrl($"{u}?sig=ok", host));
            return Task.FromResult(map);
        }

        public void ReportHostFailure(string host, int? statusCode)
        {
            if (string.Equals(host, badHost, StringComparison.OrdinalIgnoreCase)) _badReported = true;
        }
    }

    [Fact]
    public async Task SignedUrl_5xx_failure_invalidates_bad_host_batch_and_fails_over_immediately()
    {
        var requestsByHost = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var cdn = await CustomCdn.StartAsync(async ctx =>
        {
            var host = ctx.Request.Host.Host;
            requestsByHost.AddOrUpdate(host, 1, (_, n) => n + 1);
            if (host == "bad-signed.cdn.test")
            {
                ctx.Response.StatusCode = 502;
                return;
            }
            var data = FakeCdn.Content(0, 2048);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength = data.Length;
            await ctx.Response.Body.WriteAsync(data);
        });

        var signer = new FailoverSigner("other", "bad-signed.cdn.test", "good-signed.cdn.test");
        using var app = new PrefillApp(cdn.Port, extra: s => s.AddSingleton<IUrlSigner>(signer));
        app.Unleash();
        await app.CacheUnknown(Host);

        var files = Enumerable.Range(1, 4).Select(i => new PrefillItem(Host, $"/signed502/{i}", 2048)).ToList();
        var id = await app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("other", Host, "s502", "Signed 502 Failover", PrefillReason.Install, 0, null, [], files),
            CancellationToken.None);

        // Must complete fast via immediate host failover (NOT waiting 30s retry backoff)
        var done = await app.WaitFor(id, j => !JobStates.Open(j.State), 15);
        Assert.Equal(JobStates.Done, done.State);
        Assert.Equal(4, done.ItemsDone);
        Assert.Equal(0, done.ItemsFailed);
        Assert.True(requestsByHost.GetValueOrDefault("good-signed.cdn.test") >= 4);
        Assert.True(Volatile.Read(ref signer.SignCalls) >= 2);
    }

    private sealed class ComboHostPoolSigner(
        string service,
        string badHost,
        string goodHost,
        bool hostlessInitial = false) : IUrlSigner, ICdnHostPool
    {
        public string Service => service;
        private volatile bool _badFailed;
        public int SignCalls;
        public ConcurrentQueue<(string Host, int? Status)> HostFailures { get; } = new();
        public ConcurrentQueue<(string Host, int? Status)> PoolFailures { get; } = new();

        public string? PickHost(string gameId, string defaultHost, IReadOnlySet<string> failedHosts) =>
            new[] { badHost, goodHost }.FirstOrDefault(h => !failedHosts.Contains(h));

        public void ReportFailure(string host, int? statusCode) => PoolFailures.Enqueue((host, statusCode));

        public void ReportHostFailure(string host, int? statusCode)
        {
            HostFailures.Enqueue((host, statusCode));
            if (string.Equals(host, badHost, StringComparison.OrdinalIgnoreCase))
                _badFailed = true;
        }

        public Task<IReadOnlyDictionary<string, string>> SignAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct) =>
            throw new NotSupportedException("PrefillEngine should call SignUrlsAsync");

        public Task<IReadOnlyDictionary<string, SignedUrl>> SignUrlsAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct)
        {
            Interlocked.Increment(ref SignCalls);
            IReadOnlyDictionary<string, SignedUrl> map;
            if (!_badFailed)
            {
                map = hostlessInitial
                    ? uris.ToDictionary(u => u, u => new SignedUrl(u, null))
                    : uris.ToDictionary(u => u, u => new SignedUrl($"{u}?for={badHost}", badHost));
            }
            else
            {
                map = uris.ToDictionary(u => u, u => new SignedUrl($"{u}?for={goodHost}", goodHost));
            }
            return Task.FromResult(map);
        }
    }

    [Fact]
    public async Task Signer_and_HostPool_502_invalidates_signed_batch_and_resigns_for_next_host()
    {
        const string badHost = "bad-combo-a.cdn.test";
        const string goodHost = "good-combo-b.cdn.test";
        var goodHostRequests = new ConcurrentQueue<string>();

        await using var cdn = await CustomCdn.StartAsync(async ctx =>
        {
            var host = ctx.Request.Host.Host;
            if (string.Equals(host, badHost, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 502;
                return;
            }
            var target = ctx.Request.Query["for"].ToString();
            goodHostRequests.Enqueue(target);
            // Reject stale signatures issued for badHost with 400 (not 403, so PrefillEngine cannot recover via 403-resign)
            if (!string.Equals(target, goodHost, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            var data = FakeCdn.Content(0, 2048);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength = data.Length;
            await ctx.Response.Body.WriteAsync(data);
        });

        var combo = new ComboHostPoolSigner("other", badHost, goodHost, hostlessInitial: false);
        using var app = new PrefillApp(cdn.Port, extra: s =>
        {
            s.AddSingleton<IUrlSigner>(combo);
            s.AddSingleton<ICdnHostPool>(combo);
        });
        app.Unleash();
        await app.CacheUnknown(Host);

        var files = Enumerable.Range(1, 6).Select(i => new PrefillItem(Host, $"/combo502/{i}", 2048)).ToList();
        var id = await app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("other", Host, "c502", "Combo 502 Failover", PrefillReason.Install, 0, null, [], files),
            CancellationToken.None);

        var done = await app.WaitFor(id, j => !JobStates.Open(j.State), 15);
        Assert.Equal(JobStates.Done, done.State);
        Assert.Equal(6, done.ItemsDone);
        Assert.Equal(0, done.ItemsFailed);
        Assert.Contains(combo.PoolFailures, f => f.Host == badHost && f.Status == 502);
        Assert.Contains(combo.HostFailures, f => f.Host == badHost && f.Status == 502);
        Assert.True(Volatile.Read(ref combo.SignCalls) >= 2);
        Assert.True(goodHostRequests.Count >= 6);
        Assert.All(goodHostRequests, q => Assert.Equal(goodHost, q));
    }

    [Fact]
    public async Task Signer_and_HostPool_404_invalidates_hostless_signed_batch_and_resigns_for_cdn_host()
    {
        const string badCacheHost = "cache-combo-a.cdn.test";
        const string goodCdnHost = "cdn-combo-b.cdn.test";
        var goodHostTokens = new ConcurrentQueue<string>();

        await using var cdn = await CustomCdn.StartAsync(async ctx =>
        {
            var host = ctx.Request.Host.Host;
            if (string.Equals(host, badCacheHost, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            var target = ctx.Request.Query["for"].ToString();
            goodHostTokens.Enqueue(target);
            // Require CDN-signed query param with 400 (not 403) so un-invalidated hostless cache entries fail immediately
            if (!string.Equals(target, goodCdnHost, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            var data = FakeCdn.Content(0, 2048);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength = data.Length;
            await ctx.Response.Body.WriteAsync(data);
        });

        var combo = new ComboHostPoolSigner("other", badCacheHost, goodCdnHost, hostlessInitial: true);
        using var app = new PrefillApp(cdn.Port, extra: s =>
        {
            s.AddSingleton<IUrlSigner>(combo);
            s.AddSingleton<ICdnHostPool>(combo);
        });
        app.Unleash();
        await app.CacheUnknown(Host);

        // item.Host intentionally differs from badCacheHost (picked by pool) to verify hostless SignedUrl(uri, null) invalidation
        var files = Enumerable.Range(1, 6).Select(i => new PrefillItem(Host, $"/combo404/{i}", 2048)).ToList();
        var id = await app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("other", Host, "c404", "Combo 404 Failover", PrefillReason.Install, 0, null, [], files),
            CancellationToken.None);

        var done = await app.WaitFor(id, j => !JobStates.Open(j.State), 15);
        Assert.Equal(JobStates.Done, done.State);
        Assert.Equal(6, done.ItemsDone);
        Assert.Equal(0, done.ItemsFailed);
        Assert.Contains(combo.PoolFailures, f => f.Host == badCacheHost && f.Status == 404);
        Assert.Contains(combo.HostFailures, f => f.Host == badCacheHost && f.Status == 404);
        Assert.True(Volatile.Read(ref combo.SignCalls) >= 2);
        Assert.True(goodHostTokens.Count >= 6);
        Assert.All(goodHostTokens, q => Assert.Equal(goodCdnHost, q));
    }

    [Fact]
    public async Task SignedUrl_404_failure_without_host_pool_fails_over_when_signer_switches_hosts()
    {
        var requestsByHost = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var cdn = await CustomCdn.StartAsync(async ctx =>
        {
            var host = ctx.Request.Host.Host;
            requestsByHost.AddOrUpdate(host, 1, (_, n) => n + 1);
            if (string.Equals(host, "bad404-signed.cdn.test", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            var data = FakeCdn.Content(0, 2048);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength = data.Length;
            await ctx.Response.Body.WriteAsync(data);
        });

        var signer = new FailoverSigner("other", "bad404-signed.cdn.test", "good404-signed.cdn.test");
        using var app = new PrefillApp(cdn.Port, extra: s => s.AddSingleton<IUrlSigner>(signer));
        app.Unleash();
        await app.CacheUnknown(Host);

        var files = Enumerable.Range(1, 4).Select(i => new PrefillItem(Host, $"/signed404/{i}", 2048)).ToList();
        var id = await app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("other", Host, "s404", "Signed 404 Failover", PrefillReason.Install, 0, null, [], files),
            CancellationToken.None);

        var done = await app.WaitFor(id, j => !JobStates.Open(j.State), 15);
        Assert.Equal(JobStates.Done, done.State);
        Assert.Equal(4, done.ItemsDone);
        Assert.Equal(0, done.ItemsFailed);
        Assert.True(requestsByHost.GetValueOrDefault("good404-signed.cdn.test") >= 4);
        Assert.True(Volatile.Read(ref signer.SignCalls) >= 2);
    }

    private sealed class StubbornSigner(string service, string badHost, string goodHost) : IUrlSigner, ICdnHostPool
    {
        public string Service => service;
        public string? PickHost(string gameId, string defaultHost, IReadOnlySet<string> failedHosts) =>
            new[] { badHost, goodHost }.FirstOrDefault(h => !failedHosts.Contains(h));
        public void ReportFailure(string host, int? statusCode) { }
        public Task<IReadOnlyDictionary<string, string>> SignAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct) =>
            throw new NotSupportedException();
        // Intentionally ignores ReportHostFailure and keeps returning badHost + ?for=badHost
        public Task<IReadOnlyDictionary<string, SignedUrl>> SignUrlsAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, SignedUrl>>(
                uris.ToDictionary(u => u, u => new SignedUrl($"{u}?for={badHost}", badHost), StringComparer.Ordinal));
    }

    [Fact]
    public async Task PrefillEngine_never_forwards_failed_host_query_to_picked_failover_host()
    {
        const string badHost = "stubborn-bad.cdn.test";
        const string goodHost = "stubborn-good.cdn.test";
        var goodQueries = new ConcurrentQueue<string>();

        await using var cdn = await CustomCdn.StartAsync(async ctx =>
        {
            var host = ctx.Request.Host.Host;
            if (string.Equals(host, badHost, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            goodQueries.Enqueue(ctx.Request.QueryString.Value ?? "");
            var data = FakeCdn.Content(0, 2048);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength = data.Length;
            await ctx.Response.Body.WriteAsync(data);
        });

        var poolSigner = new StubbornSigner("other", badHost, goodHost);
        using var app = new PrefillApp(cdn.Port, extra: s =>
        {
            s.AddSingleton<IUrlSigner>(poolSigner);
            s.AddSingleton<ICdnHostPool>(poolSigner);
        });
        app.Unleash();
        await app.CacheUnknown(Host);

        var id = await app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("other", Host, "stubborn", "Stubborn", PrefillReason.Install, 0, null, [], [new PrefillItem(Host, "/stubborn/1", 2048)]),
            CancellationToken.None);

        var done = await app.WaitFor(id, j => !JobStates.Open(j.State), 15);
        Assert.Equal(JobStates.Done, done.State);
        Assert.NotEmpty(goodQueries);
        Assert.All(goodQueries, q => Assert.DoesNotContain(badHost, q, StringComparison.OrdinalIgnoreCase));
    }
}
