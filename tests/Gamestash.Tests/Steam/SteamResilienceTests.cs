using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Gamestash.Data;
using Gamestash.Notify;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Steam;
using Gamestash.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SteamKit2;
using SteamKit2.CDN;

namespace Gamestash.Tests.Steam;

public sealed class SteamResilienceTests
{
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class ProbeStub(Func<string, double?> fn) : ICdnProbe
    {
        public Task<double?> MeasureAsync(string url, CancellationToken ct) => Task.FromResult(fn(url));
    }

    private sealed class StubSession : ISteamSession
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ulong SteamId { get; init; } = 76561198000000099;
        public string? PersonaName { get; init; } = "stub";
        public Task Closed => _closed.Task;
        public IReadOnlyList<LicenseInfo>? Licenses { get; set; }
        public event Action<IReadOnlyList<LicenseInfo>>? LicensesChanged;
        public event Action<uint>? PlayingChanged { add { } remove { } }
        public string? RenewedToken { get; init; }
        public List<CdnHost> Hosts { get; init; } = [];
        public Func<uint, uint, ulong, string, string, Task<DownloadedManifest>>? OnManifest { get; init; }
        public Func<uint, uint, string, Task<CdnAuthToken?>>? OnCdnToken { get; init; }
        public Func<IReadOnlyCollection<uint>, Task<IReadOnlyList<PicsEntry>>>? OnAppInfo { get; init; }
        public Func<IReadOnlyCollection<LicenseInfo>, Task<IReadOnlyList<PicsEntry>>>? OnPackageInfo { get; init; }
        public Func<uint, Task<PicsChanges>>? OnChanges { get; init; }

        public void EmitLicenses(IReadOnlyList<LicenseInfo> l)
        {
            Licenses = l;
            LicensesChanged?.Invoke(l);
        }

        public void Close() => _closed.TrySetResult();

        public Task<IReadOnlyList<PicsEntry>> AppInfoAsync(IReadOnlyCollection<uint> appIds, CancellationToken ct) =>
            OnAppInfo is not null ? OnAppInfo(appIds) : Task.FromResult<IReadOnlyList<PicsEntry>>([]);

        public Task<IReadOnlyList<PicsEntry>> PackageInfoAsync(IReadOnlyCollection<LicenseInfo> packages, CancellationToken ct) =>
            OnPackageInfo is not null ? OnPackageInfo(packages) : Task.FromResult<IReadOnlyList<PicsEntry>>([]);

        public Task<PicsChanges> ChangesSinceAsync(uint changeNumber, CancellationToken ct) =>
            OnChanges is not null ? OnChanges(changeNumber) : Task.FromResult(new PicsChanges(changeNumber, false, [], []));

        public Task<IReadOnlyList<CdnHost>> CdnHostsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<CdnHost>>(Hosts);

        public Task<CdnAuthToken?> CdnAuthTokenAsync(uint appId, uint depotId, string host, CancellationToken ct) =>
            OnCdnToken is not null ? OnCdnToken(appId, depotId, host) : Task.FromResult<CdnAuthToken?>(null);

        public Task<DownloadedManifest> ManifestAsync(uint appId, uint depotId, ulong manifestId, string branch, string host, CancellationToken ct) =>
            OnManifest is not null ? OnManifest(appId, depotId, manifestId, branch, host)
                : Task.FromResult(new DownloadedManifest(FakeSteam.MakeManifest(depotId, manifestId), null));

        public Task<IReadOnlyList<PlayedGame>> PlayedAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PlayedGame>>([]);
        public Task<byte[]> DepotKeyAsync(uint appId, uint depotId, CancellationToken ct) => Task.FromResult(FakeSteam.DepotKey(depotId));
        public ValueTask DisposeAsync() { _closed.TrySetResult(); return ValueTask.CompletedTask; }
    }

    private sealed class StubConnector(Func<string, string, Task<ISteamSession>> fn) : ISteamConnector
    {
        public Task<ISteamSession> ConnectAsync(string accountName, string refreshToken, CancellationToken ct) => fn(accountName, refreshToken);
    }

    private sealed class TempData : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        public GamestashConfig Config { get; }
        public Db Db { get; }
        public Settings Settings { get; }
        public long UserId { get; }

        public TempData()
        {
            Directory.CreateDirectory(Dir);
            Config = GamestashConfig.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GAMESTASH_DATA_DIR"] = Dir,
                ["GAMESTASH_CACHE_DIR"] = Path.Combine(Dir, "cache"),
                ["GAMESTASH_WEB_DIR"] = Path.Combine(Dir, "web"),
            }).Build());
            Db = new Db(Config);
            Db.Migrate();
            Settings = new Settings(Db);
            UserId = new Gamestash.Users.UserStore(Db, TimeProvider.System).Create("sam", "Sam", "x", true, false).Id;
        }

        public void Dispose()
        {
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
        }
    }

    private static AppInfo MakeApp(uint id, params DepotInfo[] depots) =>
        new(id, 1, $"App {id}", "game", null, null, null, null, [], depots, [], [], null);

    private static DepotInfo MakeDepot(uint id, string[] os, string? arch = null, uint? dlcAppId = null, uint? fromApp = null, bool withManifest = true, string branch = "public") =>
        new(id, null, os, arch, null, false, null, dlcAppId, fromApp, fromApp is not null,
            withManifest ? new Dictionary<string, ManifestRef> { [branch] = new(id * 100UL, 1000, 500) } : new Dictionary<string, ManifestRef>());

    // ------------------------------------------------------------------ 1 & 2: CDN ranking, pool & signer
    [Fact]
    public async Task CdnRanking_does_not_lock_out_when_sample_is_null_or_all_probes_fail_and_excludes_failed_hosts()
    {
        using var data = new TempData();
        var clock = new ManualTime(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new SteamStore(data.Db, data.Settings, clock, new Changes(), new NoPlayLog());
        var manifests = new ManifestStore(data.Config, store, NullLogger<ManifestStore>.Instance);
        var ranking = new CdnRanking(data.Settings, new ProbeStub(u => u.Contains("good", StringComparison.Ordinal) ? 5e6 : null), manifests, clock, NullLogger<CdnRanking>.Instance);

        var session = new StubSession
        {
            Hosts =
            [
                new("dead-zero.example", "CDN", 0),
                new("cache-healthy.example", "SteamCache", 10),
                new("good.example", "SteamCache", 20),
            ],
        };

        // 1) No manifests on disk yet (Sample() == null): must NOT set MeasuredAt > 0 (stays Due), prefers SteamCache
        var noSample = await ranking.MeasureAsync(session, default);
        Assert.Equal(0, noSample.MeasuredAt);
        Assert.True(ranking.Due);
        Assert.Equal("cache-healthy.example", noSample.Hosts[0].Host);

        // 2) Add a manifest on disk so Sample() is non-null, and probe with one failing and one working host
        var sampleManifest = new ManifestChunks(441, 1, [new ChunkRef(new string('a', 40), 500_000, 600_000)]);
        manifests.Save(new DownloadedManifest(sampleManifest, null));

        var partial = await ranking.MeasureAsync(session, default);
        Assert.True(partial.MeasuredAt > 0);
        Assert.False(ranking.Due);
        Assert.Equal(["good.example"], partial.Hosts.Select(h => h.Host));

        // 3) Now all probes fail -> must NOT lock out for 24h (MeasuredAt = 0, Due = true) and preserves working host
        var allFail = new CdnRanking(data.Settings, new ProbeStub(_ => null), manifests, clock, NullLogger<CdnRanking>.Instance);
        var afterFail = await allFail.MeasureAsync(session, default);
        Assert.Equal(0, afterFail.MeasuredAt);
        Assert.True(allFail.Due);
        Assert.Equal(["good.example"], afterFail.Hosts.Select(h => h.Host));
    }

    [Fact]
    public async Task SteamCdnPool_rotates_on_failure_and_signs_cdn_tokens_with_resign_on_403()
    {
        using var data = new TempData();
        var clock = new ManualTime(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new SteamStore(data.Db, data.Settings, clock, new Changes(), new NoPlayLog());
        var manifests = new ManifestStore(data.Config, store, NullLogger<ManifestStore>.Instance);
        var library = new SteamLibrary(store);
        var vault = new TokenVault(RandomNumberGenerator.GetBytes(32));
        var acc = store.Link(1, 76561198000000010, "sam", vault.Protect("tok"));
        var tokenCalls = 0;

        var session = new StubSession
        {
            SteamId = 76561198000000010,
            Hosts =
            [
                new("cache1.steamcontent.example", "SteamCache", 10),
                new("cdn1.akamai.example", "CDN", 5),
            ],
            OnCdnToken = (_, _, host) =>
            {
                tokenCalls++;
                return Task.FromResult<CdnAuthToken?>(new CdnAuthToken($"?t=v{tokenCalls}", clock.GetUtcNow().AddMinutes(10)));
            },
        };
        var accounts = new SteamAccounts(store, vault, new StubConnector((_, _) => Task.FromResult<ISteamSession>(session)), new NoGameModeSignals(), library, clock, NullLogger<SteamAccounts>.Instance);
        accounts.Start(acc);
        for (var i = 0; i < 100 && accounts.Sessions().Count == 0; i++) await Task.Delay(20);
        try
        {
            var ranking = new CdnRanking(data.Settings, new ProbeStub(_ => 5e6), manifests, clock, NullLogger<CdnRanking>.Instance);
            var pool = new SteamCdnPool(ranking, accounts, clock, NullLogger<SteamCdnPool>.Instance);

            // Initial sign picks SteamCache without query token and leaves Host null for pool failover
            var first = await pool.SignUrlsAsync("730", ["/depot/2347770/chunk/abc"], default);
            Assert.Equal("/depot/2347770/chunk/abc", first["/depot/2347770/chunk/abc"].PathAndQuery);
            Assert.Null(first["/depot/2347770/chunk/abc"].Host);

            var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var h1 = pool.PickHost("730", "cache1.steamcontent.example", failed);
            Assert.Equal("cache1.steamcontent.example", h1);

            // Fail cache1 -> pool rotates to cdn1
            pool.ReportFailure(h1!, 502);
            var h2 = pool.PickHost("730", "cache1.steamcontent.example", failed);
            Assert.Equal("cdn1.akamai.example", h2);

            // Signing while cdn1 is active attaches GetCDNAuthToken
            var signedCdn = await pool.SignUrlsAsync("730", ["/depot/2347770/chunk/abc"], default);
            Assert.Equal("/depot/2347770/chunk/abc?t=v1", signedCdn["/depot/2347770/chunk/abc"].PathAndQuery);
            Assert.Equal("cdn1.akamai.example", signedCdn["/depot/2347770/chunk/abc"].Host);
            Assert.Equal(1, tokenCalls);

            // Cached token reused before expiry
            await pool.SignUrlsAsync("730", ["/depot/2347770/chunk/def"], default);
            Assert.Equal(1, tokenCalls);

            // 403 evicts token and cools down cdn1; advancing past cooldown restores cache1
            pool.ReportHostFailure("cdn1.akamai.example", 403);
            clock.Advance(TimeSpan.FromMinutes(20));
            Assert.Equal("cache1.steamcontent.example", pool.PickHost("730", "cache1.steamcontent.example", failed));
        }
        finally
        {
            await accounts.Stop(acc.Id);
        }
    }

    private static Server MakeServer(string host, string type, int load, float weightedLoad = 0, string? vhost = null, int port = 80,
        Server.ConnectionProtocol protocol = Server.ConnectionProtocol.HTTP, bool steamChinaOnly = false, bool useAsProxy = false, uint[]? allowedAppIds = null)
    {
        Server s = new System.Net.DnsEndPoint(host, port);
        static void Set(Server target, string prop, object? value) =>
            typeof(Server).GetProperty(prop)!.SetValue(target, value);
        Set(s, nameof(Server.Type), type);
        Set(s, nameof(Server.Load), load);
        Set(s, nameof(Server.WeightedLoad), weightedLoad);
        Set(s, nameof(Server.VHost), vhost ?? host);
        Set(s, nameof(Server.Port), port);
        Set(s, nameof(Server.Protocol), protocol);
        Set(s, nameof(Server.SteamChinaOnly), steamChinaOnly);
        Set(s, nameof(Server.UseAsProxy), useAsProxy);
        Set(s, nameof(Server.AllowedAppIds), allowedAppIds ?? []);
        return s;
    }

    [Fact]
    public void SteamKitNet_SelectCdnServers_filters_china_proxy_https_and_vhost_mismatch()
    {
        var servers = new[]
        {
            MakeServer("china.example", "SteamCache", 1, steamChinaOnly: true),
            MakeServer("proxy.example", "SteamCache", 1, useAsProxy: true),
            MakeServer("restricted.example", "SteamCache", 1, allowedAppIds: [730]),
            MakeServer("https.example", "SteamCache", 1, port: 443, protocol: Server.ConnectionProtocol.HTTPS),
            MakeServer("vhost-mismatch.example", "SteamCache", 1, vhost: "other.example"),
            MakeServer("cdn-zero.example", "CDN", 0),
            MakeServer("cdn-ok.example", "CDN", 20, weightedLoad: 15),
            MakeServer("cache-ok.example", "SteamCache", 30, weightedLoad: 25, vhost: "cache-ok.example"),
        };

        var selected = SteamKitSession.SelectCdnServers(servers);
        Assert.Equal(["cache-ok.example", "cdn-ok.example", "cdn-zero.example"], selected.Select(s => s.Host));
    }

    // ------------------------------------------------------------------ 3: HTTP-PICS & Token errors
    [Fact]
    public void ParseHttpPicsPayload_handles_plain_and_gzip_and_rejects_empty()
    {
        const string vdf = """
            "appinfo" { "appid" "730" "common" { "name" "Counter-Strike 2" "type" "Game" } }
            """;
        var plainBytes = Encoding.UTF8.GetBytes(vdf);
        var plainKv = SteamKitSession.ParseHttpPicsPayload(plainBytes);
        Assert.NotNull(plainKv);
        Assert.Equal("Counter-Strike 2", plainKv!["common"]["name"].Value);

        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(plainBytes);
        var gzKv = SteamKitSession.ParseHttpPicsPayload(ms.ToArray());
        Assert.NotNull(gzKv);
        Assert.Equal("Counter-Strike 2", gzKv!["common"]["name"].Value);

        Assert.Null(SteamKitSession.ParseHttpPicsPayload([]));
        Assert.Null(SteamKitSession.ParseHttpPicsPayload(Encoding.UTF8.GetBytes("\"appinfo\" {}")));
    }

    [Fact]
    public void IsPermanentTokenError_does_not_permanently_lock_AccessDenied()
    {
        Assert.False(SteamKitSession.IsPermanentTokenError(EResult.AccessDenied));
        Assert.True(SteamKitSession.IsPermanentTokenError(EResult.InvalidPassword));
        Assert.True(SteamKitSession.IsPermanentTokenError(EResult.Expired));
        Assert.True(SteamKitSession.IsPermanentTokenError(EResult.Revoked));
    }

    // ------------------------------------------------------------------ 4 & 11 & 12: ReverseGuard, Spool (depot_id, sha), ManifestStore
    [Fact]
    public void ReverseGuard_ignores_forward_range_and_head_and_batches_db_writes()
    {
        using var data = new TempData();
        var clock = new ManualTime(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var accessor = new HttpContextAccessor();
        using var guard = new ReverseGuard(data.Db, clock, new FakeSignals(), NullLogger<ReverseGuard>.Instance, accessor);

        guard.Imported("/depot/441/chunk/aa", 440, 441);
        var key = new ObjectKey("steam", "/depot/441/chunk/aa", "steam", "x");

        // Initial Range 0-524287 marks served
        var ctx1 = new DefaultHttpContext();
        ctx1.Request.Method = HttpMethods.Get;
        ctx1.Request.Headers.Range = "bytes=0-524287";
        accessor.HttpContext = ctx1;
        Assert.False(guard.Refetch(key, "10.0.0.5"));

        // Forward Range 524288-1048575 from same PC must NOT count as rejection
        var ctx2 = new DefaultHttpContext();
        ctx2.Request.Method = HttpMethods.Get;
        ctx2.Request.Headers.Range = "bytes=524288-1048575";
        accessor.HttpContext = ctx2;
        Assert.False(guard.Refetch(key, "10.0.0.5"));

        // HEAD request from same PC must NOT count as rejection
        var ctxHead = new DefaultHttpContext();
        ctxHead.Request.Method = HttpMethods.Head;
        accessor.HttpContext = ctxHead;
        Assert.False(guard.Refetch(key, "10.0.0.5"));

        // Batch write is still queued (not yet written synchronously during HTTP request)
        using (var c = data.Db.Open())
            Assert.Equal("new", c.ExecuteScalar<string>("SELECT state FROM steam_reverse WHERE uri = '/depot/441/chunk/aa'"));

        // Stats() flushes pending writes and sees "served" with 0 rejections
        var stats = guard.Stats(440);
        Assert.Equal((1, 1, 0, 0), (stats.Imported, stats.Served, stats.Accepted, stats.Rejected));

        // Full re-request from offset 0 within window counts as rejection
        var ctxRetry = new DefaultHttpContext();
        ctxRetry.Request.Method = HttpMethods.Get;
        accessor.HttpContext = ctxRetry;
        Assert.True(guard.Refetch(key, "10.0.0.5"));
        Assert.Equal(1, guard.Stats(440).Rejected);
    }

    [Fact]
    public async Task ReverseImport_spools_identical_sha_for_two_different_depots_independently()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var payload = new byte[120_000];
            for (var i = 0; i < payload.Length; i++) payload[i] = (byte)"gamestash-shared-chunk-"[i % 23];
            var sha = Convert.ToHexStringLower(SHA1.HashData(payload));
            var adler = SteamKit2.CDN.DepotChunk.AdlerHash(payload);
            var key1 = FakeSteam.DepotKey(441);
            var key2 = FakeSteam.DepotKey(446);
            var packed = ChunkBuilder.Packed(payload, new ChunkTemplate(ChunkFormat.Lzma, [], null))!.Length;
            var compressed = 16 + (packed / 16 + 1) * 16;

            using (var before = new SteamApp(dir))
            {
                var vault = before.Get<TokenVault>();
                using var c = before.Get<Db>().Open();
                foreach (var (depot, key) in new[] { (441u, key1), (446u, key2) })
                {
                    c.Execute("INSERT INTO steam_reverse_depots (depot_id, key, format, zstd_extra, content_type) VALUES (@d, @k, 'Lzma', NULL, NULL)",
                        new { d = (long)depot, k = vault.Protect(Convert.ToBase64String(key)) });
                    c.Execute(
                        """
                        INSERT INTO steam_reverse_spool (sha, app_id, depot_id, compressed, uncompressed, checksum, received_at)
                        VALUES (@sha, 440, @d, @compressed, @n, @adler, 0)
                        """,
                        new { sha, d = (long)depot, compressed, n = payload.Length, adler = (long)adler });
                    var spool = Path.Combine(before.Get<CacheStore>().Root, ".reverse");
                    Directory.CreateDirectory(spool);
                    File.WriteAllBytes(Path.Combine(spool, $"{depot}_{sha}"), payload);
                }
            }

            using var after = new SteamApp(dir);
            var cache = after.Get<CacheStore>();
            var uri1 = $"/depot/441/chunk/{sha}";
            var uri2 = $"/depot/446/chunk/{sha}";
            for (var i = 0; i < 200 && (cache.Find("steam", uri1) is null || cache.Find("steam", uri2) is null); i++)
                await Task.Delay(50);

            Assert.NotNull(cache.Find("steam", uri1));
            Assert.NotNull(cache.Find("steam", uri2));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void ManifestStore_Save_handles_concurrent_saves_without_tmp_collision()
    {
        using var data = new TempData();
        var clock = new ManualTime(DateTimeOffset.UtcNow);
        var store = new SteamStore(data.Db, data.Settings, clock, new Changes(), new NoPlayLog());
        var manifests = new ManifestStore(data.Config, store, NullLogger<ManifestStore>.Instance);
        // LoadFromFile opens the fixture exclusively: read the bytes shared so ManifestTests (running in parallel) never collides
        DepotManifest full;
        using (var fs = new FileStream(Fixtures.PathOf("manifest_1004_7604377918839582995.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            full = DepotManifest.Deserialize(fs)!;
        var dm = new DownloadedManifest(SteamKitSession.ChunksOf(full), full);

        Parallel.For(0, 8, _ => manifests.Save(dm));
        Assert.True(manifests.Has(1004, 7604377918839582995));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(manifests.Dir, "1004"), "*.tmp"));
    }

    [Fact]
    public void ChunkBuilder_ZstdPackers_reuses_compressor_across_chunks()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var t = new ChunkTemplate(ChunkFormat.Zstd, [1, 2, 3, 4], null);
        using var zstd = new ChunkBuilder.ZstdPackers();

        for (var i = 0; i < 3; i++)
        {
            var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat($"chunk-payload-{i}-", 500)));
            var packed = ChunkBuilder.Packed(data, t)!.Length;
            var compressed = (uint)(16 + (packed / 16 + 1) * 16 + 64);
            var info = new DepotManifest.ChunkData(SHA1.HashData(data), SteamKit2.CDN.DepotChunk.AdlerHash(data), 0, compressed, (uint)data.Length);

            var built = ChunkBuilder.Build(data, info, t, key, out var why, zstd);
            Assert.Equal(BuildFailure.None, why);
            var back = new byte[data.Length];
            Assert.Equal(data.Length, SteamKit2.CDN.DepotChunk.Process(info, built!, back, key));
            Assert.Equal(data, back);
        }
    }

    // ------------------------------------------------------------------ 5: DepotSelector.Select
    [Fact]
    public void Elite_Dangerous_requires_a_license_for_the_VR_demo_but_not_for_shared_redistributables()
    {
        var game = MakeApp(359320,
            MakeDepot(228990, ["windows"], fromApp: 228980, withManifest: false),
            MakeDepot(359321, ["windows"]), MakeDepot(359326, ["windows"]),
            MakeDepot(419273, ["windows"], arch: "64", fromApp: 419270) with { SharedInstall = false });
        var redist = MakeApp(228980, MakeDepot(228990, ["windows"]));
        var horizons = MakeApp(419270, MakeDepot(419273, ["windows"], arch: "64"));
        var account = new SteamAccount { Id = 1, UserId = 1, SteamId = 76561197960265729, AccountName = "a" };

        IEnumerable<uint> Select(params uint[] depots)
        {
            var package = new PackageInfo(360064, 1, [359320], depots);
            var snap = SteamLibrary.Build([game, redist, horizons], [package], [(1, 360064, 1)], [account]);
            return DepotSelector.Select(game, GameSettings.Of(new SteamDefaults(), null), snap.App,
                snap.OwnedDlcs(game), snap.LicensedDepots, snap.AppsWithLicensedDepots).Select(d => d.DepotId);
        }

        Assert.Equal([228990u, 359321, 359326], Select(359321, 359323, 359326));
        Assert.Contains(419273u, Select(359321, 359326, 419273));
        Assert.Contains(419273u, Select()); // no explicit depot list
    }

    [Fact]
    public void Selection_does_not_drop_base_or_owned_dlc_depots_across_packages()
    {
        // Base package has DepotIds=[], DLC package has DepotIds=[2347779]
        var app = MakeApp(730,
            MakeDepot(2347770, []),
            MakeDepot(2347771, ["windows"]),
            MakeDepot(2347779, [], dlcAppId: 2279721));
        var packages = new List<PackageInfo>
        {
            new(1, 1, [730], []),
            new(2, 1, [2279721], [2347779]),
        };
        var acc = new SteamAccount { Id = 1, UserId = 1, SteamId = 76561197960265729, AccountName = "a" };
        var snap = SteamLibrary.Build([app], packages, [(1, 1, 1), (1, 2, 1)], [acc]);
        var settings = GameSettings.Of(new SteamDefaults(), null);

        var picked = DepotSelector.Select(app, settings, snap.App, snap.OwnedDlcs(app), snap.LicensedDepots, snap.AppsWithLicensedDepots)
            .Select(d => d.DepotId).ToList();
        Assert.Equal([2347770u, 2347771u, 2347779u], picked);

        // Vice versa: base package lists DepotIds=[2347770, 2347771], DLC package has DepotIds=[]
        var packages2 = new List<PackageInfo>
        {
            new(1, 1, [730], [2347770, 2347771]),
            new(2, 1, [2279721], []),
        };
        var snap2 = SteamLibrary.Build([app], packages2, [(1, 1, 1), (1, 2, 1)], [acc]);
        var picked2 = DepotSelector.Select(app, settings, snap2.App, snap2.OwnedDlcs(app), snap2.LicensedDepots, snap2.AppsWithLicensedDepots)
            .Select(d => d.DepotId).ToList();
        Assert.Equal([2347770u, 2347771u, 2347779u], picked2);
    }

    [Fact]
    public void Selection_computes_has64_per_os_and_uses_branch_on_separate_dlc_apps()
    {
        // Linux has 64-bit, Windows only has 32-bit; also an unowned 64-bit DLC and a manifestless 64-bit depot
        var app = MakeApp(10,
            MakeDepot(11, ["windows"], arch: "32"),
            MakeDepot(12, ["linux"], arch: "64"),
            MakeDepot(13, ["windows"], arch: "64", dlcAppId: 999),
            MakeDepot(14, ["windows"], arch: "64", withManifest: false));

        var settings = new GameSettings(UpdateModes.Auto, 30, ["english"], ["windows", "linux"], "beta", null);
        var picked = DepotSelector.Select(app, settings, _ => null, new HashSet<uint>()).Select(d => d.DepotId).ToList();
        Assert.Equal([11u, 12u], picked);

        // Separate DLC app with beta branch manifest
        var dlc = MakeApp(20, MakeDepot(21, ["windows"], branch: "beta"));
        var dlcPicked = DepotSelector.Select(app, settings, id => id == 20 ? dlc : null, new HashSet<uint> { 20 });
        var dlcDepot = Assert.Single(dlcPicked, d => d.DepotId == 21);
        Assert.Equal("beta", dlcDepot.Branch);
    }

    // ------------------------------------------------------------------ 6 & 3: SteamWatcher packages & multi-account
    [Fact]
    public async Task SteamWatcher_ChangesAsync_reloads_changed_packages_and_uses_owner_session_for_apps()
    {
        using var data = new TempData();
        var clock = new ManualTime(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new SteamStore(data.Db, data.Settings, clock, new Changes(), new NoPlayLog());
        var library = new SteamLibrary(store);
        var vault = new TokenVault(RandomNumberGenerator.GetBytes(32));
        var a1 = store.Link(1, 76561198000000011, "acc1", vault.Protect("t1"));
        var a2 = store.Link(1, 76561198000000012, "acc2", vault.Protect("t2"));

        // Initially package 100 only has app 440; app 900 is owned by acc2 only
        store.ReplaceLicenses(a1.Id, [new LicenseInfo(100, 1, 0, DateTimeOffset.UtcNow)]);
        store.ReplaceLicenses(a2.Id, [new LicenseInfo(200, 2, 0, DateTimeOffset.UtcNow)]);
        store.SavePackages([new PackageInfo(100, 1, [440], [441]), new PackageInfo(200, 1, [900], [])]);
        store.SaveApps([
            MakeApp(440, MakeDepot(441, ["windows"])),
            MakeApp(900, MakeDepot(901, ["windows"])),
        ]);
        library.Rebuild();

        var s1 = new StubSession
        {
            SteamId = (ulong)a1.SteamId,
            OnChanges = _ => Task.FromResult(new PicsChanges(2000, false, [900], [100])),
            OnPackageInfo = pkgs => Task.FromResult<IReadOnlyList<PicsEntry>>(
                pkgs.Select(p => new PicsEntry(p.PackageId, 2,
                    KeyValue.LoadFromString($"\"{p.PackageId}\" {{ \"packageid\" \"{p.PackageId}\" \"appids\" {{ \"0\" \"440\" }} \"depotids\" {{ \"0\" \"441\" \"1\" \"446\" }} }}")!)).ToList()),
            // acc1 does not have token for 900 -> returns empty
            OnAppInfo = _ => Task.FromResult<IReadOnlyList<PicsEntry>>([]),
        };
        var s2 = new StubSession
        {
            SteamId = (ulong)a2.SteamId,
            OnAppInfo = ids => Task.FromResult<IReadOnlyList<PicsEntry>>(
                ids.Where(id => id == 900).Select(id => new PicsEntry(id, 50,
                    KeyValue.LoadFromString("\"appinfo\" { \"appid\" \"900\" \"common\" { \"name\" \"Updated 900\" \"type\" \"Game\" } \"depots\" { \"901\" { \"manifests\" { \"public\" { \"gid\" \"999\" \"size\" \"100\" \"download\" \"50\" } } } } }")!)).ToList()),
        };

        var accounts = new SteamAccounts(store, vault, new StubConnector((name, _) => Task.FromResult<ISteamSession>(name == "acc1" ? s1 : s2)), new NoGameModeSignals(), library, clock, NullLogger<SteamAccounts>.Instance);
        accounts.Start(a1);
        accounts.Start(a2);
        for (var i = 0; i < 100 && accounts.Sessions().Count < 2; i++) await Task.Delay(20);
        try
        {
            var sync = new LibrarySync(store, library, clock, NullLogger<LibrarySync>.Instance);
            var manifests = new ManifestStore(data.Config, store, NullLogger<ManifestStore>.Instance);
            var cache = new CacheStore(data.Config, data.Db, data.Settings, clock, new NoNotifier(), new Changes(), NullLogger<CacheStore>.Instance);
            var cdn = new CdnRanking(data.Settings, new ProbeStub(_ => 5e6), manifests, clock, NullLogger<CdnRanking>.Instance);
            var queue = new FakeQueue();
            var loader = new GameLoader(library, store, accounts, manifests, new CacheCheck(data.Db, clock), cdn, cache, queue, clock, NullLogger<GameLoader>.Instance);
            var watcher = new SteamWatcher(store, library, accounts, sync, loader, cdn, data.Db, queue, clock, NullLogger<SteamWatcher>.Instance);

            store.SetChangeNumber(1000);
            await watcher.ChangesAsync(s1, default);

            Assert.Contains(446u, library.Current.LicensedDepots);
            Assert.Equal("Updated 900", library.Current.App(900)!.Name);
            Assert.Equal(2000u, store.ChangeNumber());
        }
        finally
        {
            await accounts.Stop(a1.Id);
            await accounts.Stop(a2.Id);
        }
    }

    // ------------------------------------------------------------------ 7 & 8 & 10: GameLoader SetLoaded, DLC owner session, token_invalid, OldVersions TTL, LibrarySync
    [Fact]
    public async Task GameLoader_sets_loaded_only_on_clean_JobFinished_and_retries_after_failure()
    {
        using var data = new TempData();
        var clock = new ManualTime(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new SteamStore(data.Db, data.Settings, clock, new Changes(), new NoPlayLog());
        var library = new SteamLibrary(store);
        var vault = new TokenVault(RandomNumberGenerator.GetBytes(32));
        var acc = store.Link(1, 76561198000000021, "sam", vault.Protect("tok"));
        store.ReplaceLicenses(acc.Id, [new LicenseInfo(100, 0, 0, DateTimeOffset.UtcNow)]);
        store.SavePackages([new PackageInfo(100, 1, [440], [])]);
        store.SaveApps([MakeApp(440, MakeDepot(441, ["windows"]))]);
        library.Rebuild();

        var session = new StubSession
        {
            SteamId = (ulong)acc.SteamId,
            Hosts = [new("cache1.example", "SteamCache", 10)],
        };
        var accounts = new SteamAccounts(store, vault, new StubConnector((_, _) => Task.FromResult<ISteamSession>(session)), new NoGameModeSignals(), library, clock, NullLogger<SteamAccounts>.Instance);
        accounts.Start(acc);
        for (var i = 0; i < 100 && accounts.Sessions().Count == 0; i++) await Task.Delay(20);
        try
        {
            var sync = new LibrarySync(store, library, clock, NullLogger<LibrarySync>.Instance);
            var manifests = new ManifestStore(data.Config, store, NullLogger<ManifestStore>.Instance);
            var cache = new CacheStore(data.Config, data.Db, data.Settings, clock, new NoNotifier(), new Changes(), NullLogger<CacheStore>.Instance);
            var cdn = new CdnRanking(data.Settings, new ProbeStub(_ => 5e6), manifests, clock, NullLogger<CdnRanking>.Instance);
            var queue = new FakeQueue();
            var loader = new GameLoader(library, store, accounts, manifests, new CacheCheck(data.Db, clock), cdn, cache, queue, clock, NullLogger<GameLoader>.Instance);
            var watcher = new SteamWatcher(store, library, accounts, sync, loader, cdn, data.Db, queue, clock, NullLogger<SteamWatcher>.Instance);

            store.SetFollow(440, true);
            await watcher.ReconcileAsync(440, default);
            Assert.Single(queue.Jobs);
            // Still unloaded while job is running!
            Assert.Null(store.Game(440)!.Loaded);

            // Finished with ItemsFailed > 0 -> must NOT set Loaded!
            await watcher.HandleJobFinishedAsync(new FinishedJob(1, "steam", "440", "done", "install", ItemsFailed: 2), 440);
            Assert.Null(store.Game(440)!.Loaded);

            // Within backoff: ReconcileAsync skips re-queuing
            await watcher.ReconcileAsync(440, default);
            Assert.Single(queue.Jobs);

            // After backoff: ReconcileAsync retries; clean JobFinished sets Loaded
            clock.Advance(TimeSpan.FromMinutes(5));
            await watcher.ReconcileAsync(440, default);
            Assert.Equal(2, queue.Jobs.Count);

            await watcher.HandleJobFinishedAsync(new FinishedJob(2, "steam", "440", "done", "install", ItemsFailed: 0), 440);
            Assert.NotNull(store.Game(440)!.Loaded);
        }
        finally
        {
            await accounts.Stop(acc.Id);
        }
    }

    [Fact]
    public async Task SteamWatcher_reconciles_completed_last_job_before_HandleJobFinishedAsync_runs()
    {
        using var data = new TempData();
        var clock = new ManualTime(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new SteamStore(data.Db, data.Settings, clock, new Changes(), new NoPlayLog());
        var library = new SteamLibrary(store);
        var vault = new TokenVault(RandomNumberGenerator.GetBytes(32));
        var acc = store.Link(1, 76561198000000022, "sam", vault.Protect("tok"));
        store.ReplaceLicenses(acc.Id, [new LicenseInfo(100, 0, 0, DateTimeOffset.UtcNow)]);
        store.SavePackages([new PackageInfo(100, 1, [440], [])]);
        store.SaveApps([MakeApp(440, MakeDepot(441, ["windows"]))]);
        library.Rebuild();

        var session = new StubSession
        {
            SteamId = (ulong)acc.SteamId,
            Hosts = [new("cache1.example", "SteamCache", 10)],
        };
        var accounts = new SteamAccounts(store, vault, new StubConnector((_, _) => Task.FromResult<ISteamSession>(session)), new NoGameModeSignals(), library, clock, NullLogger<SteamAccounts>.Instance);
        accounts.Start(acc);
        for (var i = 0; i < 100 && accounts.Sessions().Count == 0; i++) await Task.Delay(20);
        try
        {
            var sync = new LibrarySync(store, library, clock, NullLogger<LibrarySync>.Instance);
            var manifests = new ManifestStore(data.Config, store, NullLogger<ManifestStore>.Instance);
            var cache = new CacheStore(data.Config, data.Db, data.Settings, clock, new NoNotifier(), new Changes(), NullLogger<CacheStore>.Instance);
            var cdn = new CdnRanking(data.Settings, new ProbeStub(_ => 5e6), manifests, clock, NullLogger<CdnRanking>.Instance);
            var jobs = new PrefillStore(data.Db, clock, new Changes());
            var queue = new StoreBackedSteamQueue(jobs);
            var loader = new GameLoader(library, store, accounts, manifests, new CacheCheck(data.Db, clock), cdn, cache, queue, clock, NullLogger<GameLoader>.Instance);
            var watcher = new SteamWatcher(store, library, accounts, sync, loader, cdn, data.Db, queue, clock, NullLogger<SteamWatcher>.Instance, jobs);

            store.SetFollow(440, true);
            await watcher.ReconcileAsync(440, default);
            var job1 = Assert.Single(queue.Enqueued);
            Assert.Equal("install", jobs.Get(job1)!.Reason);
            Assert.Null(store.Game(440)!.Loaded);

            // Simulate PrefillEngine.CompleteJobLocked finishing job1 before Task.Run(HandleJobFinishedAsync) runs.
            Assert.Equal(JobStates.Done, jobs.Complete(job1));

            // Bump depot 441 manifest to v2 and reconcile immediately.
            var v2Depot = new DepotInfo(441, null, ["windows"], null, null, false, null, null, null, false,
                new Dictionary<string, ManifestRef> { ["public"] = new(44101UL, 1000, 500) });
            store.SaveApps([MakeApp(440, v2Depot)]);
            library.Rebuild();
            await watcher.ReconcileAsync(440, default);

            Assert.Equal(2, queue.Enqueued.Count);
            var job2 = queue.Enqueued[1];
            Assert.Equal("update", jobs.Get(job2)!.Reason);
            var loadedAfterV1 = SteamStore.LoadedOf(store.Game(440));
            Assert.NotNull(loadedAfterV1);
            Assert.Equal(44100UL, loadedAfterV1![441]);
            var v2Map = new Dictionary<uint, ulong> { [441] = 44101UL };
            Assert.True(loader.IsVersionActive(440, v2Map));

            // Late HandleJobFinishedAsync for job1 must neither overwrite Loaded to v2 nor wipe active v2 tracking.
            await watcher.HandleJobFinishedAsync(new FinishedJob(job1, "steam", "440", JobStates.Done, "install", ItemsFailed: 0), 440);
            var loadedAfterLateEvent = SteamStore.LoadedOf(store.Game(440));
            Assert.NotNull(loadedAfterLateEvent);
            Assert.Equal(44100UL, loadedAfterLateEvent![441]);
            Assert.True(loader.IsVersionActive(440, v2Map));
        }
        finally
        {
            await accounts.Stop(acc.Id);
        }
    }

    private sealed class StoreBackedSteamQueue(PrefillStore store) : IPrefillQueue
    {
        public List<long> Enqueued { get; } = [];
        public event Action<FinishedJob>? JobFinished { add { } remove { } }
        public DateTimeOffset? EstimateFinish(long bytes) => null;
        public int Cancel(string? service, string? gameId) => 0;

        public Task<long> EnqueueAsync(PrefillJob job, CancellationToken ct)
        {
            var id = store.Insert(job);
            Enqueued.Add(id);
            return Task.FromResult(id);
        }
    }

    [Fact]
    public async Task GameLoader_ManifestAsync_uses_dlc_owner_fails_over_hosts_and_rejects_non_owner()
    {
        using var data = new TempData();
        var clock = new ManualTime(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new SteamStore(data.Db, data.Settings, clock, new Changes(), new NoPlayLog());
        var library = new SteamLibrary(store);
        var vault = new TokenVault(RandomNumberGenerator.GetBytes(32));
        var baseAcc = store.Link(1, 76561198000000031, "base", vault.Protect("t1"));
        var dlcAcc = store.Link(1, 76561198000000032, "dlc", vault.Protect("t2"));

        store.ReplaceLicenses(baseAcc.Id, [new LicenseInfo(1, 0, 0, DateTimeOffset.UtcNow)]);
        store.ReplaceLicenses(dlcAcc.Id, [new LicenseInfo(2, 0, 0, DateTimeOffset.UtcNow)]);
        store.SavePackages([new PackageInfo(1, 1, [730], []), new PackageInfo(2, 1, [2279721], [2347779, 901])]);
        store.SaveApps([
            MakeApp(730, MakeDepot(2347770, []), MakeDepot(2347779, [], dlcAppId: 2279721)),
            MakeApp(2279721,
                MakeDepot(901, [], fromApp: 900) with { SharedInstall = false },
                MakeDepot(902, [], fromApp: 900) with { SharedInstall = false }) with { Type = "dlc", ParentId = 730 }
        ]);
        library.Rebuild();

        var manifestCalls = new ConcurrentBag<(uint Depot, string Account, string Host)>();
        var baseSession = new StubSession
        {
            SteamId = (ulong)baseAcc.SteamId,
            Hosts = [new("bad.example", "SteamCache", 1), new("good.example", "SteamCache", 2)],
            OnManifest = (_, depot, gid, _, host) =>
            {
                manifestCalls.Add((depot, "base", host));
                if (host == "bad.example") throw new HttpRequestException("502");
                return Task.FromResult(new DownloadedManifest(FakeSteam.MakeManifest(depot, gid), null));
            },
        };
        var dlcSession = new StubSession
        {
            SteamId = (ulong)dlcAcc.SteamId,
            Hosts = [new("bad.example", "SteamCache", 1), new("good.example", "SteamCache", 2)],
            OnManifest = (_, depot, gid, _, host) =>
            {
                manifestCalls.Add((depot, "dlc", host));
                if (host == "bad.example") throw new HttpRequestException("502");
                return Task.FromResult(new DownloadedManifest(FakeSteam.MakeManifest(depot, gid), null));
            },
        };

        var accounts = new SteamAccounts(store, vault, new StubConnector((name, _) => Task.FromResult<ISteamSession>(name == "base" ? baseSession : dlcSession)), new NoGameModeSignals(), library, clock, NullLogger<SteamAccounts>.Instance);
        accounts.Start(baseAcc);
        accounts.Start(dlcAcc);
        for (var i = 0; i < 100 && accounts.Sessions().Count < 2; i++) await Task.Delay(20);
        try
        {
            var manifests = new ManifestStore(data.Config, store, NullLogger<ManifestStore>.Instance);
            var cache = new CacheStore(data.Config, data.Db, data.Settings, clock, new NoNotifier(), new Changes(), NullLogger<CacheStore>.Instance);
            var cdn = new CdnRanking(data.Settings, new ProbeStub(_ => 5e6), manifests, clock, NullLogger<CdnRanking>.Instance);
            var loader = new GameLoader(library, store, accounts, manifests, new CacheCheck(data.Db, clock), cdn, cache, new FakeQueue(), clock, NullLogger<GameLoader>.Instance);

            var (_, _, sel) = await loader.CheckAsync(730, default);
            Assert.Equal(3, sel.Count);
            var linked = Assert.Single(sel, d => d.DepotId == 901);
            Assert.Equal(900u, linked.AppId);
            Assert.Equal(2279721u, linked.DlcAppId);
            Assert.Contains((901u, "dlc", "good.example"), manifestCalls);
            Assert.DoesNotContain(manifestCalls, c => c.Depot == 902 || (c.Depot == 901 && c.Account == "base"));
            // Depot 2347779 (DlcAppId 2279721) must have used dlcSession, NOT baseSession, and failed over from bad.example to good.example
            Assert.Contains((2347779u, "dlc", "good.example"), manifestCalls);
            Assert.Contains((2347770u, "base", "good.example"), manifestCalls);
            Assert.DoesNotContain(manifestCalls, c => c.Depot == 2347779 && c.Account == "base");

            // If DLC owner goes offline, SessionFor(2279721) MUST return null (never baseSession fallback)
            await accounts.Stop(dlcAcc.Id);
            Assert.Null(accounts.SessionFor(2279721));
        }
        finally
        {
            await accounts.Stop(baseAcc.Id);
            await accounts.Stop(dlcAcc.Id);
        }
    }

    [Fact]
    public async Task SteamAccounts_clears_token_invalid_on_connect_without_renewed_token()
    {
        using var data = new TempData();
        var clock = new ManualTime(DateTimeOffset.UtcNow);
        var store = new SteamStore(data.Db, data.Settings, clock, new Changes(), new NoPlayLog());
        var library = new SteamLibrary(store);
        var vault = new TokenVault(RandomNumberGenerator.GetBytes(32));
        var acc = store.Link(1, 76561198000000041, "sam", vault.Protect("tok"));
        store.SetTokenInvalid(acc.Id);
        Assert.True(store.Account(acc.Id)!.TokenInvalid);

        var session = new StubSession { SteamId = (ulong)acc.SteamId, RenewedToken = null };
        var accounts = new SteamAccounts(store, vault, new StubConnector((_, _) => Task.FromResult<ISteamSession>(session)), new NoGameModeSignals(), library, clock, NullLogger<SteamAccounts>.Instance);
        accounts.Start(acc);
        for (var i = 0; i < 100 && accounts.Sessions().Count == 0; i++) await Task.Delay(20);
        try
        {
            Assert.False(store.Account(acc.Id)!.TokenInvalid);
        }
        finally
        {
            await accounts.Stop(acc.Id);
        }
    }

    [Fact]
    public async Task LibrarySync_handles_LicensesChanged_immediately_on_session_start()
    {
        using var data = new TempData();
        var clock = new ManualTime(DateTimeOffset.UtcNow);
        var store = new SteamStore(data.Db, data.Settings, clock, new Changes(), new NoPlayLog());
        var library = new SteamLibrary(store);
        var vault = new TokenVault(RandomNumberGenerator.GetBytes(32));
        var acc = store.Link(1, 76561198000000051, "sam", vault.Protect("tok"));
        var sync = new LibrarySync(store, library, clock, NullLogger<LibrarySync>.Instance);

        var session = new StubSession
        {
            SteamId = (ulong)acc.SteamId,
            Licenses = null,
            OnPackageInfo = pkgs => Task.FromResult<IReadOnlyList<PicsEntry>>(
                pkgs.Select(p => new PicsEntry(p.PackageId, 1,
                    KeyValue.LoadFromString($"\"{p.PackageId}\" {{ \"packageid\" \"{p.PackageId}\" \"appids\" {{ \"0\" \"440\" }} }}")!)).ToList()),
            OnAppInfo = _ => Task.FromResult<IReadOnlyList<PicsEntry>>([new PicsEntry(440, 1, Fixtures.Kv("app_440.vdf"))]),
        };

        var task = sync.OnSessionAsync(acc, session);
        await Task.Delay(30);
        session.EmitLicenses([new LicenseInfo(100, 0, 0, DateTimeOffset.UtcNow)]);
        await task;

        Assert.Single(library.Current.Games);
        // Subsequent LicensesChanged update also triggers sync
        session.EmitLicenses([new LicenseInfo(100, 0, 0, DateTimeOffset.UtcNow), new LicenseInfo(101, 0, 0, DateTimeOffset.UtcNow)]);
        for (var i = 0; i < 50 && store.Licenses().Count < 2; i++) await Task.Delay(20);
        Assert.Equal(2, store.Licenses().Count);
        session.Close();
    }

    [Fact]
    public async Task ReverseImport_does_not_overwrite_existing_or_inflight_cache_entry_and_leaves_no_temp_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var payload = new byte[120_000];
            for (var i = 0; i < payload.Length; i++) payload[i] = (byte)"multi-slice-test-"[i % 17];
            var sha = Convert.ToHexStringLower(SHA1.HashData(payload));
            var adler = SteamKit2.CDN.DepotChunk.AdlerHash(payload);
            var key = FakeSteam.DepotKey(441);
            var packed = ChunkBuilder.Packed(payload, new ChunkTemplate(ChunkFormat.Lzma, [], null))!.Length;
            var compressed = 16 + (packed / 16 + 1) * 16;
            var uri = $"/depot/441/chunk/{sha}";
            var sentinel = Encoding.UTF8.GetBytes("real-valve-bytes-already-cached");

            using (var before = new SteamApp(dir))
            {
                var cache = before.Get<CacheStore>();
                var tmp = cache.NewTempFile();
                File.WriteAllBytes(tmp, sentinel);
                cache.CommitMany(new ObjectKey("steam", uri, "steam", "cdn.example"),
                    new SliceMeta(sentinel.Length, "application/x-steam-chunk", null, null),
                    [(0L, tmp, sentinel.Length)]);

                var vault = before.Get<TokenVault>();
                using var c = before.Get<Db>().Open();
                c.Execute("INSERT INTO steam_reverse_depots (depot_id, key, format, zstd_extra, content_type) VALUES (@d, @k, 'Lzma', NULL, NULL)",
                    new { d = 441L, k = vault.Protect(Convert.ToBase64String(key)) });
                c.Execute(
                    """
                    INSERT INTO steam_reverse_spool (sha, app_id, depot_id, compressed, uncompressed, checksum, received_at)
                    VALUES (@sha, 440, 441, @compressed, @n, @adler, 0)
                    """,
                    new { sha, compressed, n = payload.Length, adler = (long)adler });
                var spool = Path.Combine(cache.Root, ".reverse");
                Directory.CreateDirectory(spool);
                File.WriteAllBytes(Path.Combine(spool, $"441_{sha}"), payload);
            }

            using var after = new SteamApp(dir);
            using var db = after.Get<Db>().Open();
            for (var i = 0; i < 100 && db.ExecuteScalar<int>("SELECT COUNT(*) FROM steam_reverse_spool") > 0; i++)
                await Task.Delay(50);

            Assert.Equal(0, db.ExecuteScalar<int>("SELECT COUNT(*) FROM steam_reverse_spool"));
            // Original cached bytes must NOT have been overwritten by ReverseImport
            var cached = after.Get<CacheFiles>().TryCached("steam", uri, sentinel.Length);
            Assert.Equal(sentinel, cached);
            // ReverseGuard must NOT record it as rebuilt when skipped
            Assert.Equal(0, after.Get<ReverseGuard>().Stats(440).Imported);
            // No orphaned temp files left behind
            var tempDir = Path.Combine(after.Get<CacheStore>().Root, ".tmp");
            if (Directory.Exists(tempDir)) Assert.Empty(Directory.EnumerateFiles(tempDir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task SteamOldVersions_refused_expires_after_ttl_and_skips_when_owner_offline()
    {
        using var data = new TempData();
        var clock = new ManualTime(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new SteamStore(data.Db, data.Settings, clock, new Changes(), new NoPlayLog());
        var library = new SteamLibrary(store);
        var vault = new TokenVault(RandomNumberGenerator.GetBytes(32));
        var acc = store.Link(data.UserId, 76561198000000061, "sam", vault.Protect("tok"));
        store.ReplaceLicenses(acc.Id, [new LicenseInfo(100, 0, 0, DateTimeOffset.UtcNow)]);
        store.SavePackages([new PackageInfo(100, 1, [440], [])]);
        store.SaveApps([MakeApp(440, MakeDepot(441, ["windows"]))]);
        library.Rebuild();

        var failManifest = true;
        var session = new StubSession
        {
            SteamId = (ulong)acc.SteamId,
            Hosts = [new("cache1.example", "SteamCache", 10)],
            OnManifest = (_, depot, gid, _, _) =>
            {
                if (failManifest) throw new InvalidOperationException("refused");
                return Task.FromResult(new DownloadedManifest(FakeSteam.MakeManifest(depot, gid), null));
            },
        };

        var accounts = new SteamAccounts(store, vault, new StubConnector((_, _) => Task.FromResult<ISteamSession>(session)), new NoGameModeSignals(), library, clock, NullLogger<SteamAccounts>.Instance);
        var sync = new LibrarySync(store, library, clock, NullLogger<LibrarySync>.Instance);
        var manifests = new ManifestStore(data.Config, store, NullLogger<ManifestStore>.Instance);
        var cache = new CacheStore(data.Config, data.Db, data.Settings, clock, new NoNotifier(), new Changes(), NullLogger<CacheStore>.Instance);
        var cdn = new CdnRanking(data.Settings, new ProbeStub(_ => 5e6), manifests, clock, NullLogger<CdnRanking>.Instance);
        var loader = new GameLoader(library, store, accounts, manifests, new CacheCheck(data.Db, clock), cdn, cache, new FakeQueue(), clock, NullLogger<GameLoader>.Instance);
        var watcher = new SteamWatcher(store, library, accounts, sync, loader, cdn, data.Db, new FakeQueue(), clock, NullLogger<SteamWatcher>.Instance);

        // Fresh product info timestamp so FindAsync runs
        await watcher.ChangesAsync(session, default);
        // Seed a >512 MiB depot entry in cache_objects so FindAsync tries to fetch its manifest
        using (var c = data.Db.Open())
            c.Execute(
                """
                INSERT INTO cache_objects (ident, uri, service, host, grp, total, stored_bytes, slice_count, created_at, last_access)
                VALUES ('steam', '/depot/441/chunk/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'steam', 'x', '441', 600000000, 600000000, 1, 0, 0)
                """);

        var oldVersions = new SteamOldVersions(watcher, library, store, accounts, manifests, cdn, loader, cache, data.Db, clock, NullLogger<SteamOldVersions>.Instance);

        // 1) Owner offline: returns empty without caching in _refused
        Assert.Empty(await oldVersions.FindAsync(100, default));

        // 2) Owner connects, manifest fails -> cached in _refused
        accounts.Start(acc);
        for (var i = 0; i < 100 && accounts.Sessions().Count == 0; i++) await Task.Delay(20);
        try
        {
            Assert.Empty(await oldVersions.FindAsync(100, default));

            // Now manifest would succeed, but within TTL it is still skipped
            failManifest = false;
            Assert.Empty(await oldVersions.FindAsync(100, default));

            // After RefusedTtl expires, FindAsync retries and finds the old chunk!
            clock.Advance(SteamOldVersions.RefusedTtl + TimeSpan.FromMinutes(1));
            await watcher.ChangesAsync(session, default);
            var found = await oldVersions.FindAsync(100, default);
            Assert.Single(found);
        }
        finally
        {
            await accounts.Stop(acc.Id);
        }
    }

    [Fact]
    public async Task SteamCdnPool_uses_shared_depot_owner_appid_and_respects_preferred_and_failed_hosts()
    {
        using var data = new TempData();
        var clock = new ManualTime(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new SteamStore(data.Db, data.Settings, clock, new Changes(), new NoPlayLog());
        var manifests = new ManifestStore(data.Config, store, NullLogger<ManifestStore>.Instance);
        var library = new SteamLibrary(store);
        var vault = new TokenVault(RandomNumberGenerator.GetBytes(32));
        var acc = store.Link(data.UserId, 76561198000000071, "sam", vault.Protect("tok"));
        store.ReplaceLicenses(acc.Id, [new LicenseInfo(100, 0, 0, DateTimeOffset.UtcNow)]);
        store.SavePackages([new PackageInfo(100, 1, [730], [])]);
        // Game 730 uses shared depot 228981 from app 228980 (Steamworks Common Redistributables)
        store.SaveApps([
            MakeApp(730, MakeDepot(2347770, ["windows"]), MakeDepot(228981, ["windows"], fromApp: 228980)),
            MakeApp(228980, MakeDepot(228981, ["windows"])),
        ]);
        library.Rebuild();

        var tokenRequests = new ConcurrentBag<(uint AppId, uint DepotId, string Host)>();
        var session = new StubSession
        {
            SteamId = (ulong)acc.SteamId,
            Hosts =
            [
                new("cdn-a.akamai.example", "CDN", 5),
                new("cdn-b.fastly.example", "CDN", 10),
            ],
            OnCdnToken = (appId, depotId, host) =>
            {
                tokenRequests.Add((appId, depotId, host));
                return Task.FromResult<CdnAuthToken?>(new CdnAuthToken($"?t=for_{host}_{appId}", clock.GetUtcNow().AddMinutes(10)));
            },
        };
        var accounts = new SteamAccounts(store, vault, new StubConnector((_, _) => Task.FromResult<ISteamSession>(session)), new NoGameModeSignals(), library, clock, NullLogger<SteamAccounts>.Instance);
        accounts.Start(acc);
        for (var i = 0; i < 100 && accounts.Sessions().Count == 0; i++) await Task.Delay(20);
        try
        {
            var ranking = new CdnRanking(data.Settings, new ProbeStub(_ => 5e6), manifests, clock, NullLogger<CdnRanking>.Instance, library);
            var pool = new SteamCdnPool(ranking, accounts, clock, NullLogger<SteamCdnPool>.Instance, library);

            // Both hosts in cooldown -> SignUrlsAsync with failedHosts={cdn-a} and preferredHost=cdn-b must sign for cdn-b using owner app 228980!
            pool.ReportFailure("cdn-a.akamai.example", 403);
            pool.ReportFailure("cdn-b.fastly.example", 502);
            var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cdn-a.akamai.example" };
            var signed = await pool.SignUrlsAsync(
                "730",
                ["/depot/228981/chunk/abc", "/depot/2347770/chunk/def"],
                preferredHost: "cdn-b.fastly.example",
                failedHosts: failed,
                default);

            Assert.Equal("cdn-b.fastly.example", signed["/depot/228981/chunk/abc"].Host);
            Assert.Equal("/depot/228981/chunk/abc?t=for_cdn-b.fastly.example_228980", signed["/depot/228981/chunk/abc"].PathAndQuery);
            Assert.Equal("/depot/2347770/chunk/def?t=for_cdn-b.fastly.example_730", signed["/depot/2347770/chunk/def"].PathAndQuery);
            Assert.Contains((228980u, 228981u, "cdn-b.fastly.example"), tokenRequests);
            Assert.Contains((730u, 2347770u, "cdn-b.fastly.example"), tokenRequests);
        }
        finally
        {
            await accounts.Stop(acc.Id);
        }
    }

    [Fact]
    public async Task CdnRanking_MeasureAsync_signs_cdn_tokens_and_filters_incompatible_hosts()
    {
        using var data = new TempData();
        var clock = new ManualTime(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new SteamStore(data.Db, data.Settings, clock, new Changes(), new NoPlayLog());
        var manifests = new ManifestStore(data.Config, store, NullLogger<ManifestStore>.Instance);
        var library = new SteamLibrary(store);
        store.SaveApps([MakeApp(730, MakeDepot(441, ["windows"]))]);
        library.Rebuild();

        manifests.Save(new DownloadedManifest(new ManifestChunks(441, 1, [new ChunkRef(new string('b', 40), 500_000, 600_000)]), null));
        var probedUrls = new List<string>();
        var ranking = new CdnRanking(data.Settings, new ProbeStub(u =>
        {
            probedUrls.Add(u);
            return u.Contains("t=cdn_tok", StringComparison.Ordinal) ? 4e6 : null;
        }), manifests, clock, NullLogger<CdnRanking>.Instance, library);

        var session = new StubSession
        {
            Hosts =
            [
                new("https.example", "CDN", 5, Port: 443, Https: true),
                new("port8080.example", "SteamCache", 5, Port: 8080),
                new("vhost.example", "SteamCache", 5, VHost: "other.example"),
                new("cdn-auth.example", "CDN", 10),
            ],
            OnCdnToken = (appId, depotId, host) =>
                Task.FromResult<CdnAuthToken?>(appId == 730 && depotId == 441 && host == "cdn-auth.example"
                    ? new CdnAuthToken("?t=cdn_tok", clock.GetUtcNow().AddMinutes(5))
                    : null),
        };

        var state = await ranking.MeasureAsync(session, default);
        Assert.Single(probedUrls);
        Assert.Equal($"http://cdn-auth.example/depot/441/chunk/{new string('b', 40)}?t=cdn_tok", probedUrls[0]);
        Assert.Single(state.Hosts);
        Assert.Equal("cdn-auth.example", state.Hosts[0].Host);
    }

    [Fact]
    public void SteamKitNet_SelectCdnServers_returns_empty_without_http_port80_direct_servers()
    {
        var servers = new[]
        {
            MakeServer("https.example", "CDN", 1, port: 443, protocol: Server.ConnectionProtocol.HTTPS),
            MakeServer("altport.example", "SteamCache", 1, port: 8080, protocol: Server.ConnectionProtocol.HTTP),
            MakeServer("vhost.example", "SteamCache", 1, vhost: "other.example", port: 80, protocol: Server.ConnectionProtocol.HTTP),
        };

        Assert.Empty(SteamKitSession.SelectCdnServers(servers));
    }

    [Fact]
    public async Task ReverseImport_TemplateAsync_signs_cdn_auth_token_for_cdn_nodes()
    {
        var payload = new byte[64_000];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 251);
        var sha = Convert.ToHexStringLower(SHA1.HashData(payload));
        var depotKey = FakeSteam.DepotKey(441);
        var packed = ChunkBuilder.Packed(payload, new ChunkTemplate(ChunkFormat.Lzma, [], null))!;
        // Encrypt with DepotKey using SteamKit2's AES+HMAC (or SymmetricEncryptWithIV)
        var iv = new byte[16];
        using var aes = Aes.Create();
        aes.Key = depotKey;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var encIv = aes.CreateEncryptor();
        var encIvBytes = encIv.TransformFinalBlock(iv, 0, 16);
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.IV = iv;
        using var encBody = aes.CreateEncryptor();
        var encData = encBody.TransformFinalBlock(packed, 0, packed.Length);
        var chunkBytes = new byte[16 + encData.Length];
        Buffer.BlockCopy(encIvBytes, 0, chunkBytes, 0, 16);
        Buffer.BlockCopy(encData, 0, chunkBytes, 16, encData.Length);

        await using var cdn = await FakeCdn.StartAsync();
        cdn.CustomHandler = async ctx =>
        {
            if (ctx.Request.Query["t"] != "rev_tok")
            {
                ctx.Response.StatusCode = 403;
                return true;
            }
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength = chunkBytes.Length;
            await ctx.Response.Body.WriteAsync(chunkBytes);
            return true;
        };

        using var app = new Gamestash.Tests.Prefill.PrefillApp(cdn.Port);
        await app.Admin();
        var store = app.Service<SteamStore>();
        var library = app.Service<SteamLibrary>();
        var vault = app.Service<TokenVault>();
        var clock = app.Service<TimeProvider>();
        var acc = store.Link(1, 76561198000000081, "sam", vault.Protect("tok"));
        store.ReplaceLicenses(acc.Id, [new LicenseInfo(100, 0, 0, DateTimeOffset.UtcNow)]);
        store.SavePackages([new PackageInfo(100, 1, [440], [])]);
        store.SaveApps([MakeApp(440, MakeDepot(441, ["windows"]))]);
        library.Rebuild();

        var file = new DepotManifest.FileData("bin/game.dat", new byte[20], 0, (ulong)payload.Length, new byte[20], "", false, 1);
        file.Chunks.Add(new DepotManifest.ChunkData(Convert.FromHexString(sha), 0, 0, (uint)chunkBytes.Length, (uint)payload.Length));
        var manifest = new DepotManifest
        {
            DepotID = 441,
            ManifestGID = 1001,
            CreationTime = DateTime.UtcNow,
            FilenamesEncrypted = false,
            Files = [file],
        };

        var session = new StubSession
        {
            SteamId = (ulong)acc.SteamId,
            Hosts = [new("cdn-rev.akamai.example", "CDN", 5)],
            OnManifest = (_, depot, gid, _, _) => Task.FromResult(new DownloadedManifest(new ManifestChunks(depot, gid, [new ChunkRef(sha, (uint)chunkBytes.Length, (uint)payload.Length)]), manifest)),
            OnCdnToken = (appId, depotId, host) =>
                Task.FromResult<CdnAuthToken?>(appId == 440 && depotId == 441 && host == "cdn-rev.akamai.example"
                    ? new CdnAuthToken("?t=rev_tok", DateTimeOffset.UtcNow.AddMinutes(5))
                    : null),
        };

        // Create ReverseImport directly using app's CacheFiles / CacheStore / ManifestStore with StubSession-backed SteamAccounts
        var testAccounts = new SteamAccounts(store, vault, new StubConnector((_, _) => Task.FromResult<ISteamSession>(session)), new NoGameModeSignals(), library, clock, NullLogger<SteamAccounts>.Instance);
        testAccounts.Start(acc);
        for (var i = 0; i < 100 && testAccounts.Sessions().Count == 0; i++) await Task.Delay(20);
        try
        {
            var manifests = app.Service<ManifestStore>();
            var cache = app.Service<CacheStore>();
            var files = app.Service<CacheFiles>();
            var cdnRank = app.Service<CdnRanking>();
            var loader = new GameLoader(library, store, testAccounts, manifests, new CacheCheck(app.Service<Db>(), clock), cdnRank, cache, new FakeQueue(), clock, NullLogger<GameLoader>.Instance);
            var ri = new ReverseImport(library, testAccounts, manifests, loader, cdnRank, cache, files,
                app.Service<ReverseGuard>(), app.Service<Db>(), vault, app.Service<Changes>(), clock, NullLogger<ReverseImport>.Instance);

            var plan = await ri.StartAsync(440, 1, default);
            Assert.Empty(plan.Depots);
        }
        finally
        {
            await testAccounts.Stop(acc.Id);
        }
    }
}
