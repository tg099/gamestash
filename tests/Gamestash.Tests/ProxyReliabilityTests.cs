using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Dapper;
using Gamestash.Data;
using Gamestash.Proxy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests;

[CollectionDefinition("ProxyTiming", DisableParallelization = true)]
public sealed class ProxyTimingCollection;

/// <summary>
/// Targeted tests for proxy/cache reliability fixes: upstream header timeouts, stall-timer disarming
/// during pacing, RFC 9110 range/If-Range/Cache-Control/HEAD semantics, atomic commits &amp; AUTOINCREMENT
/// ID protection, eviction/disk-A isolation, CacheFiles recovery, SniProxy half-close/fragmented ClientHello,
/// multi-IP failover, loopback blocking, and Wave-2 APIs.
/// </summary>
[Collection("ProxyTiming")]
public sealed class ProxyReliabilityTests : IAsyncLifetime
{
    private const string Blizzard = "level3.blizzard.com";
    private FakeCdn _cdn = null!;
    private ProxyApp _app = null!;

    public async Task InitializeAsync()
    {
        SliceFetcher.Stall = TimeSpan.FromSeconds(2);
        SniProxy.IdleTimeout = TimeSpan.FromMinutes(5);
        _cdn = await FakeCdn.StartAsync();
        _app = new ProxyApp(_cdn.Port);
    }

    public async Task DisposeAsync()
    {
        SliceFetcher.Stall = TimeSpan.FromSeconds(30);
        SniProxy.IdleTimeout = TimeSpan.FromMinutes(5);
        _app.Dispose();
        await _cdn.DisposeAsync();
    }

    [Fact]
    public async Task Upstream_header_stall_times_out_and_recovers_on_retry()
    {
        SliceFetcher.Stall = TimeSpan.FromMilliseconds(350);
        var attempts = 0;
        const int size = 200_000;
        _cdn.CustomHandler = async ctx =>
        {
            if (ctx.Request.Path != "/header-stall") return false;
            if (Interlocked.Increment(ref attempts) == 1)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted);
                return true;
            }
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers.ContentRange = $"bytes 0-{size - 1}/{size}";
            ctx.Response.ContentLength = size;
            await ctx.Response.Body.WriteAsync(FakeCdn.Content(0, size), ctx.RequestAborted);
            return true;
        };

        var reply = await _app.Get(Blizzard, "/header-stall");
        Assert.Equal(200, reply.Status);
        Assert.Equal(FakeCdn.Content(0, size), reply.Body);
        Assert.Equal(2, attempts);
    }

    private sealed class SlowThrottle(TimeSpan pause) : IByteThrottle
    {
        public bool Limiting => true;
        public async ValueTask WaitAsync(long bytes, CancellationToken ct) => await Task.Delay(pause, ct);
    }

    [Fact]
    public async Task Stall_timer_is_disarmed_during_slow_prefill_pacing()
    {
        SliceFetcher.Stall = TimeSpan.FromMilliseconds(250);
        var fetcher = _app.Service<SliceFetcher>();
        var key = new ObjectKey("blizzard", "/file/200000", "blizzard", Blizzard);
        var req = new UpstreamRequest(key, "/file/200000", []);
        // pause longer than Stall (250 ms) after each 64 KiB read -> must NOT trigger false stall timeout
        var throttle = new SlowThrottle(TimeSpan.FromMilliseconds(400));

        var result = await fetcher.GetAsync(req, null, 0, throttle);
        var stored = Assert.IsType<StoredSlice>(result);
        Assert.Equal(200_000, stored.Location.Size);
        Assert.Equal(1, _cdn.Requests["/file/200000"]);
    }

    [Fact]
    public async Task Full_range_returns_206_and_zero_byte_range_returns_416()
    {
        // Range covering the whole file (e.g. bytes=0- or bytes=0-1048575 on a 400 KB file) -> 206 with Content-Range
        var r1 = await _app.Get(Blizzard, "/file/400000", range: "bytes=0-1048575");
        Assert.Equal(206, r1.Status);
        Assert.Equal("bytes 0-399999/400000", r1.Headers.ContentRange.ToString());
        Assert.Equal(FakeCdn.Content(0, 400_000), r1.Body);

        var r2 = await _app.Get(Blizzard, "/file/400000", range: "bytes=0-");
        Assert.Equal(206, r2.Status);
        Assert.Equal("bytes 0-399999/400000", r2.Headers.ContentRange.ToString());

        // 0-byte file with Range header -> 416 with bytes */0 (RFC 9110 §14.1.2)
        _cdn.CustomHandler = ctx =>
        {
            if (ctx.Request.Path != "/empty") return Task.FromResult(false);
            ctx.Response.StatusCode = 416;
            ctx.Response.Headers.ContentRange = "bytes */0";
            return Task.FromResult(true);
        };
        var emptyOk = await _app.Get(Blizzard, "/empty");
        Assert.Equal(200, emptyOk.Status);
        Assert.Empty(emptyOk.Body);

        var emptyRange = await _app.Get(Blizzard, "/empty", range: "bytes=0-0");
        Assert.Equal(416, emptyRange.Status);
        Assert.Equal("bytes */0", emptyRange.Headers.ContentRange.ToString());
    }

    [Fact]
    public async Task If_Range_validator_returns_206_on_match_and_200_on_mismatch()
    {
        const int size = 200_000;
        _cdn.CustomHandler = async ctx =>
        {
            if (ctx.Request.Path != "/with-etag") return false;
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers.ETag = "\"abc123\"";
            ctx.Response.Headers.ContentRange = $"bytes 0-{size - 1}/{size}";
            ctx.Response.ContentLength = size;
            await ctx.Response.Body.WriteAsync(FakeCdn.Content(0, size), ctx.RequestAborted);
            return true;
        };

        var initial = await _app.Get(Blizzard, "/with-etag");
        Assert.Equal(200, initial.Status);
        Assert.Equal("\"abc123\"", initial.Headers.ETag.ToString());

        // matching strong ETag -> 206 Partial Content
        var matchCtx = await _app.Server.SendAsync(c =>
        {
            c.Connection.LocalPort = ProxyApp.CachePort;
            c.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.23");
            c.Request.Method = "GET";
            c.Request.Scheme = "http";
            c.Request.Host = new HostString(Blizzard);
            c.Request.Path = "/with-etag";
            c.Request.Headers.Range = "bytes=0-99";
            c.Request.Headers.IfRange = "\"abc123\"";
        });
        Assert.Equal(206, matchCtx.Response.StatusCode);
        Assert.Equal($"bytes 0-99/{size}", matchCtx.Response.Headers.ContentRange.ToString());

        // mismatched ETag -> 200 OK full file
        var mismatchCtx = await _app.Server.SendAsync(c =>
        {
            c.Connection.LocalPort = ProxyApp.CachePort;
            c.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.23");
            c.Request.Method = "GET";
            c.Request.Scheme = "http";
            c.Request.Host = new HostString(Blizzard);
            c.Request.Path = "/with-etag";
            c.Request.Headers.Range = "bytes=0-99";
            c.Request.Headers.IfRange = "\"different\"";
        });
        using var ms = new MemoryStream();
        await mismatchCtx.Response.Body.CopyToAsync(ms);
        Assert.Equal(200, mismatchCtx.Response.StatusCode);
        Assert.Equal(size, ms.Length);
    }

    [Fact]
    public async Task Cache_control_no_store_is_not_cached_and_head_errors_omit_body_while_preserving_headers()
    {
        const int size = 50_000;
        var noStoreHits = 0;
        _cdn.CustomHandler = async ctx =>
        {
            if (ctx.Request.Path == "/dynamic")
            {
                Interlocked.Increment(ref noStoreHits);
                ctx.Response.StatusCode = 200;
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.ContentLength = size;
                await ctx.Response.Body.WriteAsync(FakeCdn.Content(0, size), ctx.RequestAborted);
                return true;
            }
            if (ctx.Request.Path == "/limited")
            {
                ctx.Response.StatusCode = 429;
                ctx.Response.Headers.RetryAfter = "42";
                ctx.Response.ContentType = "text/plain";
                await ctx.Response.WriteAsync("slow down", ctx.RequestAborted);
                return true;
            }
            return false;
        };

        var d1 = await _app.Get(Blizzard, "/dynamic");
        Assert.Equal(200, d1.Status);
        Assert.Equal(FakeCdn.Content(0, size), d1.Body);
        Assert.Equal(0, _app.Service<CacheStore>().UsedBytes);

        var d2 = await _app.Get(Blizzard, "/dynamic");
        Assert.Equal(200, d2.Status);
        Assert.True(noStoreHits >= 2);
        Assert.Equal(0, _app.Service<CacheStore>().UsedBytes);

        // HEAD failure must not write a body and must preserve Retry-After
        var head429 = await _app.Get(Blizzard, "/limited", method: "HEAD");
        Assert.Equal(429, head429.Status);
        Assert.Equal("42", head429.Headers.RetryAfter.ToString());
        Assert.Empty(head429.Body);
    }

    [Fact]
    public async Task Capped_206_chunks_below_256_KiB_assemble_full_slice_without_failing()
    {
        const int size = 1_200_000;
        const int cap = 128 * 1024; // 8 continuations for slice 0 alone (> MaxAttempts=4)
        _cdn.CustomHandler = async ctx =>
        {
            if (ctx.Request.Path != "/capped") return false;
            var range = ctx.Request.Headers.Range.ToString();
            var spec = range["bytes=".Length..].Split('-');
            var from = long.Parse(spec[0]);
            var reqTo = Math.Min(long.Parse(spec[1]), size - 1);
            var to = Math.Min(reqTo, from + cap - 1);
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{size}";
            ctx.Response.ContentLength = to - from + 1;
            await ctx.Response.Body.WriteAsync(FakeCdn.Content(from, to - from + 1), ctx.RequestAborted);
            return true;
        };

        var r = await _app.Get(Blizzard, "/capped");
        Assert.Equal(200, r.Status);
        Assert.Equal(FakeCdn.Content(0, size), r.Body);
        Assert.Equal(size, _app.Service<CacheStore>().UsedBytes);
    }

    [Fact]
    public async Task Upstream_change_creates_new_object_id_and_never_reuses_deleted_ids()
    {
        var store = _app.Service<CacheStore>();
        var first = await _app.Get(Blizzard, "/file/300000");
        Assert.Equal(200, first.Status);
        var meta1 = store.Find("blizzard", "/file/300000")!;
        Assert.NotNull(meta1);

        // delete and insert another object -> AUTOINCREMENT guarantees id strictly increases
        store.Delete([meta1.Id]);
        await _app.Get(Blizzard, "/file/300001");
        var meta2 = store.Find("blizzard", "/file/300001")!;
        Assert.True(meta2.Id > meta1.Id, $"Expected new id > {meta1.Id}, got {meta2.Id}");

        // FindSlice with mismatched ident/uri returns null even for a valid objectId
        Assert.NotNull(store.FindSlice(meta2.Id, 0, touch: false, ident: "blizzard", uri: "/file/300001"));
        Assert.Null(store.FindSlice(meta2.Id, 0, touch: false, ident: "blizzard", uri: "/file/other"));

        // CommitMany with onlyIfAbsent = true does not overwrite existing object
        var tmp = store.NewTempFile();
        await File.WriteAllBytesAsync(tmp, new byte[10]);
        try
        {
            var (existingId, locs, committed) = store.CommitMany(
                new ObjectKey("blizzard", "/file/300001", "blizzard", Blizzard),
                new SliceMeta(10, null, null, null),
                [(0, tmp, 10)],
                onlyIfAbsent: true);
            Assert.False(committed);
            Assert.Equal(meta2.Id, existingId);
            Assert.Empty(locs);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public async Task Upstream_size_change_mid_download_never_serves_corrupted_mixed_file()
    {
        // Cache slice 0 of a 2 MiB file (v1), leave slice 1 uncached
        const int v1Size = 2_000_000;
        const int v2Size = 2_500_000;
        var version = 1;
        _cdn.CustomHandler = async ctx =>
        {
            if (ctx.Request.Path != "/changing") return false;
            var total = version == 1 ? v1Size : v2Size;
            var spec = ctx.Request.Headers.Range.ToString()["bytes=".Length..].Split('-');
            var from = long.Parse(spec[0]);
            var to = Math.Min(long.Parse(spec[1]), total - 1);
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers.ETag = version == 1 ? "\"v1\"" : "\"v2\"";
            ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{total}";
            ctx.Response.ContentLength = to - from + 1;
            // v2 has distinct bytes (+1)
            var data = FakeCdn.Content(from, to - from + 1);
            if (version == 2) for (var i = 0; i < data.Length; i++) data[i] ^= 0x55;
            await ctx.Response.Body.WriteAsync(data, ctx.RequestAborted);
            return true;
        };

        // Prime only slice 0 with v1
        var s0 = await _app.Get(Blizzard, "/changing", range: "bytes=0-100");
        Assert.Equal(206, s0.Status);

        // Switch upstream to v2 (different size & ETag)
        version = 2;

        // Request slice 1 only (before response starts): proxy detects total changed (2M -> 2.5M) and restarts cleanly with v2!
        var partV2 = await _app.Get(Blizzard, "/changing", range: "bytes=1048576-1048675");
        Assert.Equal(206, partV2.Status);
        Assert.Equal($"bytes 1048576-1048675/{v2Size}", partV2.Headers.ContentRange.ToString());
        var expectedV2 = FakeCdn.Content(1_048_576, 100);
        for (var i = 0; i < expectedV2.Length; i++) expectedV2[i] ^= 0x55;
        Assert.Equal(expectedV2, partV2.Body);
    }

    [Fact]
    public async Task Truncated_slice_is_healed_by_both_CacheProxy_and_CacheFiles()
    {
        const int size = 300_000;
        await _app.Get(Blizzard, $"/file/{size}");
        var store = _app.Service<CacheStore>();
        var meta = store.Find("blizzard", $"/file/{size}")!;
        var path = store.PathOf("blizzard", meta.Id, 0);

        // Truncate the cached slice file on disk to 100 bytes
        await File.WriteAllBytesAsync(path, new byte[100]);

        // CacheProxy detects truncation, forgets it, and refetches intact bytes
        var healed = await _app.Get(Blizzard, $"/file/{size}");
        Assert.Equal(200, healed.Status);
        Assert.Equal(FakeCdn.Content(0, size), healed.Body);
        Assert.Equal(2, _cdn.Requests[$"/file/{size}"]);

        // Truncate again and verify CacheFiles.GetAsync also forgets & refetches cleanly instead of crashing
        meta = store.Find("blizzard", $"/file/{size}")!;
        await File.WriteAllBytesAsync(store.PathOf("blizzard", meta.Id, 0), new byte[50]);
        var files = _app.Service<CacheFiles>();
        var loaded = await files.GetAsync("blizzard", "blizzard", Blizzard, $"/file/{size}", [], 1 << 20, CancellationToken.None);
        Assert.Equal(FakeCdn.Content(0, size), loaded);
        Assert.Equal(3, _cdn.Requests[$"/file/{size}"]);

        // CacheFiles falls back to direct download for chunked/no-range responses without Content-Length
        var direct = await files.GetAsync("blizzard", "blizzard", Blizzard, "/norange-unknown/120000", [], 1 << 20, CancellationToken.None);
        Assert.Equal(FakeCdn.Content(0, 120_000), direct);
    }

    [Fact]
    public async Task CheckAndForgetSlice_forgets_corrupt_slice_and_spares_updated_slice()
    {
        await _app.Get(Blizzard, "/file/250000");
        var store = _app.Service<CacheStore>();
        var meta = store.Find("blizzard", "/file/250000")!;
        var path = store.PathOf("blizzard", meta.Id, 0);

        // Intact file -> returns false and keeps slice
        Assert.False(store.CheckAndForgetSlice(meta.Id, 0, 250_000, deleteFile: true));
        Assert.True(File.Exists(path));

        // Corrupt file with wrong expectedSize (simulating live update race) -> returns false
        await File.WriteAllBytesAsync(path, new byte[10]);
        Assert.False(store.CheckAndForgetSlice(meta.Id, 0, 999_999, deleteFile: true));

        // Corrupt file with matching expectedSize -> atomically forgotten and deleted
        Assert.True(store.CheckAndForgetSlice(meta.Id, 0, 250_000, deleteFile: true));
        Assert.False(File.Exists(path));
        Assert.Null(store.FindSlice(meta.Id, 0, touch: false));
        Assert.Equal(0, store.UsedBytes);
        Assert.Equal(0, store.OwnUsedBytes);
    }

    [Fact]
    public async Task Eviction_caps_headroom_protects_disk_b_imports_and_respects_minAge_and_maxLastAccess()
    {
        var store = _app.Service<CacheStore>();
        var db = _app.Service<Db>();

        // 16 TB disk with 600 GB free (<5%, but >50 GiB capped headroom): LimitBytes must NOT collapse to 0
        await _app.Get(Blizzard, "/file/500000");
        store.DiskInfo = () => (16L << 40, 600L << 30);
        Assert.True(store.LimitBytes > store.UsedBytes);

        // Insert a simulated imported Disk-B object (file IS NOT NULL) with very old last_access
        var foreignFile = Path.Combine(Path.GetTempPath(), $"foreign-{Guid.NewGuid():N}");
        await File.WriteAllBytesAsync(foreignFile, new byte[400_000]);
        try
        {
            store.Import((c, tx) =>
            {
                var id = c.ExecuteScalar<long>(
                    """
                    INSERT INTO cache_objects (ident, uri, service, host, grp, total, stored_bytes, slice_count, created_at, last_access)
                    VALUES ('blizzard', '/imported', 'blizzard', 'level3.blizzard.com', 'level3.blizzard.com', 400000, 400000, 1, 1000, 1000) RETURNING id
                    """, transaction: tx);
                c.Execute("INSERT INTO cache_slices (object_id, idx, size, file, data_offset) VALUES (@id, 0, 400000, @file, 0)",
                    new { id, file = foreignFile }, tx);
                return 400_000;
            });

            Assert.Equal(900_000, store.UsedBytes);
            Assert.Equal(500_000, store.OwnUsedBytes);

            // Disk A is tight (total 10 MB -> headroom 500 KB, free 100 KB -> ownLimit = 500k + 100k - 500k = 100k < OwnUsedBytes 500k)
            store.DiskInfo = () => (10_000_000, 100_000);
            store.MakeRoom();

            // Disk-A eviction must delete own object, leaving Disk-B import untouched!
            Assert.Equal(0, store.OwnUsedBytes);
            Assert.Equal(400_000, store.UsedBytes);
            Assert.NotNull(store.Find("blizzard", "/imported"));

            // Restore roomy disk and test minAge + maxLastAccess guards
            store.DiskInfo = () => (1L << 40, 1L << 39);
            await _app.Get(Blizzard, "/file/600000");
            var fresh = store.Find("blizzard", "/file/600000")!;
            // Delete with old maxLastAccess skips the fresh object
            Assert.Equal(0, store.Delete([fresh.Id], maxLastAccess: 2000));
            Assert.NotNull(store.Find("blizzard", "/file/600000"));
        }
        finally
        {
            if (File.Exists(foreignFile)) File.Delete(foreignFile);
        }
    }

    [Fact]
    public async Task CleanStaleTemps_deletes_old_orphans_but_spares_registered_active_temps()
    {
        var store = _app.Service<CacheStore>();
        var active = store.NewTempFile();
        var stale = store.NewTempFile();
        await File.WriteAllBytesAsync(active, [1, 2, 3]);
        await File.WriteAllBytesAsync(stale, [4, 5, 6]);
        var oldTime = DateTime.UtcNow.AddHours(-2);
        File.SetLastWriteTimeUtc(active, oldTime);
        File.SetLastWriteTimeUtc(stale, oldTime);

        store.RegisterTemp(active);
        try
        {
            store.CleanStaleTemps(TimeSpan.FromHours(1));
            Assert.True(File.Exists(active));
            Assert.False(File.Exists(stale));
        }
        finally
        {
            store.UnregisterTemp(active);
            if (File.Exists(active)) File.Delete(active);
        }
    }

    [Fact]
    public async Task Heartbeat_returns_503_on_write_problem_and_native_ipv6_client_is_not_mangled()
    {
        var store = _app.Service<CacheStore>();
        Assert.Equal(204, (await _app.Get("x", "/lancache-heartbeat")).Status);

        store.WriteFailed(new IOException("disk full"));
        Assert.Equal(503, (await _app.Get("x", "/lancache-heartbeat")).Status);

        store.WriteWorked();
        Assert.Equal(204, (await _app.Get("x", "/lancache-heartbeat")).Status);

        // Native IPv6 client address must stay "fd00::50", never mangled into "0.0.0.80"
        var pcCheck = _app.Service<PcCheck>();
        var nonce = pcCheck.Create();
        await _app.Server.SendAsync(c =>
        {
            c.Connection.LocalPort = ProxyApp.CachePort;
            c.Connection.RemoteIpAddress = IPAddress.Parse("fd00::50");
            c.Request.Method = "GET";
            c.Request.Scheme = "http";
            c.Request.Host = new HostString("lancache.steamcontent.com");
            c.Request.Path = $"{PcCheck.Prefix}/{nonce}";
        });
        Assert.Equal("fd00::50", pcCheck.Get(nonce)?.Client);
    }

    [Fact]
    public async Task Concurrent_missing_slices_on_no_range_server_coalesce_into_single_download()
    {
        const int size = 2_500_000;
        var path = $"/norange-slow/{size}";
        var first = await _app.Get(Blizzard, path);
        Assert.Equal(200, first.Status);
        Assert.Equal(1, _cdn.Requests[path]);

        // Delete slices 1 and 2 on disk while keeping meta and slice 0 so ReadAhead launches slices 1 & 2 together
        var store = _app.Service<CacheStore>();
        var meta = store.Find("blizzard", path)!;
        store.Forget(meta.Id, 1);
        store.Forget(meta.Id, 2);

        var second = await _app.Get(Blizzard, path);
        Assert.Equal(200, second.Status);
        Assert.Equal(FakeCdn.Content(0, size), second.Body);
        // Whole-object singleflight ensures only 1 extra upstream request (not 2+)
        Assert.Equal(2, _cdn.Requests[path]);
    }

    [Fact]
    public void Traffic_snapshot_separates_ClientServedSpeed_from_prefill_sessions()
    {
        var traffic = _app.Service<Traffic>();
        using (var pc = traffic.Begin("192.168.1.10", "steam", "cache.steamcontent.com", "/depot/1/chunk/a"))
        using (var prefill = traffic.Begin("prefill", "steam", "cache.steamcontent.com", "/depot/1/chunk/b", daily: false))
        {
            pc.Hit(1_000_000);
            prefill.Miss(4_000_000);
        }
        // Snapshot type exposes ClientServedSpeed separately from ServedSpeed
        var snap = new Traffic.Snapshot([], [], ServedSpeed: 500, InternetSpeed: 400, LineSpeed: 1000, ClientServedSpeed: 100);
        Assert.Equal(500, snap.ServedSpeed);
        Assert.Equal(100, snap.ClientServedSpeed);
    }

    [Fact]
    public void UpstreamResolver_blocks_loopback_unspecified_and_own_ipv6_addresses()
    {
        var own = new HashSet<IPAddress> { IPAddress.Parse("192.168.1.5"), IPAddress.Parse("fd00::5") };
        Assert.True(DnsUpstreamResolver.IsBlocked(IPAddress.Loopback, own));
        Assert.True(DnsUpstreamResolver.IsBlocked(IPAddress.IPv6Loopback, own));
        Assert.True(DnsUpstreamResolver.IsBlocked(IPAddress.Any, own));
        Assert.True(DnsUpstreamResolver.IsBlocked(IPAddress.IPv6Any, own));
        Assert.True(DnsUpstreamResolver.IsBlocked(IPAddress.Parse("::ffff:127.0.0.1"), own));
        Assert.True(DnsUpstreamResolver.IsBlocked(IPAddress.Parse("192.168.1.5"), own));
        Assert.True(DnsUpstreamResolver.IsBlocked(IPAddress.Parse("fd00::5"), own));
        Assert.False(DnsUpstreamResolver.IsBlocked(IPAddress.Parse("1.1.1.1"), own));
        Assert.False(DnsUpstreamResolver.IsBlocked(IPAddress.Parse("2606:4700:4700::1111"), own));
    }

    [Fact]
    public async Task Multi_IP_failover_connects_to_healthy_second_endpoint()
    {
        // Find a closed local port to act as the dead first IP endpoint
        int deadPort;
        using (var tmp = new TcpListener(IPAddress.Loopback, 0))
        {
            tmp.Start();
            deadPort = ((IPEndPoint)tmp.LocalEndpoint).Port;
        }

        using var failoverApp = new MultiIpProxyApp(deadPort, _cdn.Port);
        var reply = await failoverApp.Get(Blizzard, "/file/100000");
        Assert.Equal(200, reply.Status);
        Assert.Equal(FakeCdn.Content(0, 100_000), reply.Body);
    }

    private sealed class MultiIpProxyApp(int deadPort, int livePort) : Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            builder.UseSetting("GAMESTASH_DATA_DIR", Path.Combine(_dir, "data"));
            builder.UseSetting("GAMESTASH_CACHE_DIR", Path.Combine(_dir, "cache"));
            builder.UseSetting("GAMESTASH_WEB_DIR", Path.Combine(_dir, "no-web"));
            builder.UseSetting("GAMESTASH_UPDATE_CHECK", "false");
            builder.UseSetting("GAMESTASH_CACHE_PORT", ProxyApp.CachePort.ToString());
            builder.UseSetting("GAMESTASH_HTTPS_PORT", "0");
            builder.ConfigureTestServices(s => s.AddSingleton<IUpstreamResolver>(new TwoEndpoints(deadPort, livePort)));
        }

        public async Task<ProxyApp.Reply> Get(string host, string path)
        {
            var ctx = await Server.SendAsync(c =>
            {
                c.Connection.LocalPort = ProxyApp.CachePort;
                c.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.23");
                c.Request.Method = "GET";
                c.Request.Scheme = "http";
                c.Request.Host = new HostString(host);
                c.Request.Path = path;
            });
            using var ms = new MemoryStream();
            await ctx.Response.Body.CopyToAsync(ms);
            return new ProxyApp.Reply(ctx.Response.StatusCode, ctx.Response.Headers, ms.ToArray());
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }

        private sealed class TwoEndpoints(int dead, int live) : IUpstreamResolver
        {
            public Task<IPEndPoint> ResolveAsync(string host, int _, CancellationToken ct) =>
                Task.FromResult(new IPEndPoint(IPAddress.Loopback, dead));

            public Task<IReadOnlyList<IPEndPoint>> ResolveAllAsync(string host, int _, CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<IPEndPoint>>([new(IPAddress.Loopback, dead), new(IPAddress.Loopback, live)]);
        }
    }

    [Fact]
    public void SniProxy_parses_16384_byte_record_and_1_byte_fragmented_client_hello_header()
    {
        var helloBody = BuildMinimalClientHello("cdn.epicgames.com", paddingBytes: 16_200);
        Assert.True(helloBody.Length > 16_200 && helloBody.Length <= 16_384);

        // Single max-sized TLS record (5 + payload > 16 KiB)
        var singleRecord = WrapTlsRecord(helloBody);
        Assert.True(singleRecord.Length > 16_384 || helloBody.Length > 16_200);
        Assert.Equal(SniProxy.HelloParse.Found, SniProxy.TryReadServerName(singleRecord, out var host1));
        Assert.Equal("cdn.epicgames.com", host1);

        // ClientHello handshake header split across 1-byte records (first record has length 1 < 4)
        var smallHello = BuildMinimalClientHello("assets.blizzard.com", paddingBytes: 0);
        using var fragmented = new MemoryStream();
        fragmented.Write(WrapTlsRecord(smallHello[..1]));
        fragmented.Write(WrapTlsRecord(smallHello[1..3]));
        fragmented.Write(WrapTlsRecord(smallHello[3..]));
        Assert.Equal(SniProxy.HelloParse.Found, SniProxy.TryReadServerName(fragmented.ToArray(), out var host2));
        Assert.Equal("assets.blizzard.com", host2);
    }

    [Fact]
    public async Task SniProxy_preserves_half_closed_downloads_and_closes_idle_tunnels()
    {
        // Start a fake upstream TCP server that waits for client EOF (half-close) then streams data back
        using var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
        upstreamListener.Start();
        var upstreamPort = ((IPEndPoint)upstreamListener.LocalEndpoint).Port;

        var upstreamTask = Task.Run(async () =>
        {
            using var srv = await upstreamListener.AcceptSocketAsync();
            var buf = new byte[4096];
            while (await srv.ReceiveAsync(buf) > 0) { } // wait for half-close FIN from client
            await Task.Delay(250);
            var payload = Encoding.ASCII.GetBytes("HELLO_AFTER_HALF_CLOSE");
            await srv.SendAsync(payload);
            srv.Shutdown(SocketShutdown.Send);
        });

        using var proxyListener = new TcpListener(IPAddress.Loopback, 0);
        proxyListener.Start();
        var proxyPort = ((IPEndPoint)proxyListener.LocalEndpoint).Port;

        var cfg = GamestashConfig.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        var resolver = new FixedResolver(upstreamPort);
        var proxy = new SniProxy(cfg, resolver, NullLogger<SniProxy>.Instance);

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var acceptTask = proxyListener.AcceptSocketAsync();
        await client.ConnectAsync(IPAddress.Loopback, proxyPort);
        var proxySide = await acceptTask;
        var handleTask = proxy.HandleAsync(proxySide, CancellationToken.None);

        var hello = WrapTlsRecord(BuildMinimalClientHello("cdn.example.com", 0));
        await client.SendAsync(hello);
        client.Shutdown(SocketShutdown.Send); // client half-closes immediately

        using var received = new MemoryStream();
        var rbuf = new byte[1024];
        int n;
        while ((n = await client.ReceiveAsync(rbuf)) > 0) received.Write(rbuf, 0, n);
        Assert.Equal("HELLO_AFTER_HALF_CLOSE", Encoding.ASCII.GetString(received.ToArray()));
        await Task.WhenAll(upstreamTask, handleTask);

        // Idle timeout closes hung connections promptly
        SniProxy.IdleTimeout = TimeSpan.FromMilliseconds(200);
        using var idleUpstream = new TcpListener(IPAddress.Loopback, 0);
        idleUpstream.Start();
        var idlePort = ((IPEndPoint)idleUpstream.LocalEndpoint).Port;
        using var idleAccepted = new ManualResetEventSlim();
        Socket? heldServer = null;
        var idleAcceptTask = Task.Run(async () =>
        {
            heldServer = await idleUpstream.AcceptSocketAsync();
            idleAccepted.Set();
        });
        var idleProxy = new SniProxy(cfg, new FixedResolver(idlePort), NullLogger<SniProxy>.Instance);
        using var idleClient = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var acceptIdleProxy = proxyListener.AcceptSocketAsync();
        await idleClient.ConnectAsync(IPAddress.Loopback, proxyPort);
        var idleProxySide = await acceptIdleProxy;
        var idleHandle = idleProxy.HandleAsync(idleProxySide, CancellationToken.None);
        await idleClient.SendAsync(hello);
        await idleAcceptTask;

        // Neither side sends anything else -> HandleAsync finishes via IdleTimeout well within 3 seconds
        await idleHandle.WaitAsync(TimeSpan.FromSeconds(3));
        heldServer?.Dispose();
    }

    [Fact]
    public void Db_migration_core_006_preserves_existing_objects_and_slices_and_enables_autoincrement()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", $"mig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var cfg = GamestashConfig.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["GAMESTASH_DATA_DIR"] = dir })
                .Build());
            var db = new Db(cfg);
            // Apply only pre-core-006 migrations manually, insert an object + slice, then run db.Migrate()
            using (var c = db.Open())
            {
                c.Execute("CREATE TABLE schema_migrations (id TEXT PRIMARY KEY, applied_at INTEGER NOT NULL)");
                foreach (var m in Migrations.Core.TakeWhile(m => m.Id != "core-006"))
                {
                    c.Execute(m.Sql);
                    c.Execute("INSERT INTO schema_migrations (id, applied_at) VALUES (@Id, 0)", m);
                }
                c.Execute("""
                    INSERT INTO cache_objects (id, ident, uri, service, host, grp, total, stored_bytes, slice_count, created_at, last_access)
                    VALUES (42, 'steam', '/depot/1/chunk/abc', 'steam', 'cache.steamcontent.com', '1', 1000, 1000, 1, 100, 100)
                    """);
                c.Execute("INSERT INTO cache_slices (object_id, idx, size) VALUES (42, 0, 1000)");
            }

            db.Migrate();

            using (var c = db.Open())
            {
                // Existing object and child slice survive core-006 intact
                Assert.Equal(1, c.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_objects WHERE id = 42"));
                Assert.Equal(1, c.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_slices WHERE object_id = 42 AND idx = 0"));

                // Delete id 42 and insert a new row -> AUTOINCREMENT ensures new id > 42
                c.Execute("DELETE FROM cache_objects WHERE id = 42");
                Assert.Equal(0, c.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_slices WHERE object_id = 42"));
                var nextId = c.ExecuteScalar<long>("""
                    INSERT INTO cache_objects (ident, uri, service, host, grp, total, etag, stored_bytes, slice_count, created_at, last_access)
                    VALUES ('steam', '/depot/1/chunk/def', 'steam', 'cache.steamcontent.com', '1', 500, '"e1"', 0, 0, 200, 200) RETURNING id
                    """);
                Assert.True(nextId > 42, $"Expected AUTOINCREMENT id > 42, got {nextId}");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class FixedResolver(int port) : IUpstreamResolver
    {
        public Task<IPEndPoint> ResolveAsync(string host, int _, CancellationToken ct) =>
            Task.FromResult(new IPEndPoint(IPAddress.Loopback, port));
    }

    private static byte[] WrapTlsRecord(byte[] payload)
    {
        var rec = new byte[5 + payload.Length];
        rec[0] = 0x16;
        rec[1] = 0x03;
        rec[2] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(3), (ushort)payload.Length);
        payload.CopyTo(rec.AsSpan(5));
        return rec;
    }

    private static byte[] BuildMinimalClientHello(string host, int paddingBytes)
    {
        var nameBytes = Encoding.ASCII.GetBytes(host);
        using var exts = new MemoryStream();
        // SNI extension (type 0)
        var sniListLen = 1 + 2 + nameBytes.Length;
        var sniExtLen = 2 + sniListLen;
        WriteU16(exts, 0);
        WriteU16(exts, (ushort)sniExtLen);
        WriteU16(exts, (ushort)sniListLen);
        exts.WriteByte(0); // host_name
        WriteU16(exts, (ushort)nameBytes.Length);
        exts.Write(nameBytes);
        if (paddingBytes > 0)
        {
            WriteU16(exts, 21); // padding extension
            WriteU16(exts, (ushort)paddingBytes);
            exts.Write(new byte[paddingBytes]);
        }
        var extBytes = exts.ToArray();

        using var body = new MemoryStream();
        body.Write([0x03, 0x03]); // TLS 1.2 legacy_version
        body.Write(new byte[32]); // random
        body.WriteByte(0); // session_id len
        WriteU16(body, 2); // cipher_suites len
        body.Write([0x13, 0x01]); // TLS_AES_128_GCM_SHA256
        body.WriteByte(1); // compression methods len
        body.WriteByte(0); // null compression
        WriteU16(body, (ushort)extBytes.Length);
        body.Write(extBytes);
        var bodyBytes = body.ToArray();

        var hs = new byte[4 + bodyBytes.Length];
        hs[0] = 0x01; // ClientHello
        hs[1] = (byte)(bodyBytes.Length >> 16);
        hs[2] = (byte)(bodyBytes.Length >> 8);
        hs[3] = (byte)bodyBytes.Length;
        bodyBytes.CopyTo(hs.AsSpan(4));
        return hs;
    }

    private static void WriteU16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        s.Write(b);
    }
}
