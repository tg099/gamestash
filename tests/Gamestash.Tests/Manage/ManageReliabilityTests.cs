using System.Net;
using System.Text.Json;
using Dapper;
using Gamestash.Data;
using Gamestash.Games;
using Gamestash.Manage;
using Gamestash.Proxy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests.Manage;

public sealed class ManageReliabilityTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", "manage-rel-" + Guid.NewGuid().ToString("N"));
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

    private long CommitDummy(CacheStore store, string uri, byte[] data)
    {
        var tmp = store.NewTempFile();
        File.WriteAllBytes(tmp, data);
        var (id, _) = store.Commit(
            new ObjectKey("blizzard", uri, "blizzard", "level3.blizzard.com"),
            new SliceMeta(data.Length, "application/octet-stream", null, null),
            0, tmp, data.Length);
        return id;
    }

    [Fact]
    public async Task Integrity_temp_clean_preserves_active_temp_files()
    {
        var store = _app.Service<CacheStore>();
        var active = store.NewTempFile();
        var stale = store.NewTempFile();
        await File.WriteAllBytesAsync(active, new byte[128]);
        await File.WriteAllBytesAsync(stale, new byte[256]);
        var old = DateTime.UtcNow.AddHours(-3);
        File.SetLastWriteTimeUtc(active, old);
        File.SetLastWriteTimeUtc(stale, old);
        store.RegisterTemp(active);

        try
        {
            var admin = await _app.Admin();
            var job = await ManageApp.Finished(admin, await (await admin.Post("/api/manage/integrity-check", new { clean = true })).Json(HttpStatusCode.Accepted));
            var r = job.GetProperty("result");
            Assert.Equal(1, r.GetProperty("temp_files").GetInt64());
            Assert.Equal(256, r.GetProperty("temp_bytes").GetInt64());
            Assert.True(File.Exists(active));
            Assert.False(File.Exists(stale));
        }
        finally
        {
            store.UnregisterTemp(active);
        }
    }

    [Fact]
    public async Task Integrity_check_does_not_fail_with_disk_missing_during_concurrent_deletes()
    {
        var store = _app.Service<CacheStore>();
        var ids = new List<long>(1250);
        var payload = new byte[64];
        for (var i = 0; i < 1250; i++)
            ids.Add(CommitDummy(store, $"/file/rel_{i}", payload));

        var admin = await _app.Admin();
        var deleteTask = Task.Run(() => store.Delete(ids.Take(1100)));
        var post = await admin.Post("/api/manage/integrity-check", new { clean = false });
        var job = await ManageApp.Finished(admin, await post.Json(HttpStatusCode.Accepted));
        await deleteTask;

        Assert.Equal("done", job.GetProperty("state").GetString());
        Assert.Equal(150 * 64, store.UsedBytes);
        using var c = _app.Service<Db>().Open();
        Assert.Equal(150, c.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_slices"));
    }

    [Fact]
    public async Task Integrity_check_preserves_slice_repaired_before_drop()
    {
        var store = _app.Service<CacheStore>();
        var payload = new byte[1024];
        var id = CommitDummy(store, "/file/corrupt_check", payload);
        var path = store.PathOf("blizzard", id, 0);

        // Make the file shorter on disk, then repair it before CheckAndForgetSlice runs: CheckAndForgetSlice must keep it
        using (var fs = File.OpenWrite(path)) fs.SetLength(100);
        await File.WriteAllBytesAsync(path, payload);
        Assert.False(store.CheckAndForgetSlice(id, 0, payload.Length, deleteFile: true));
        Assert.True(File.Exists(path));
        Assert.Equal(1024, store.UsedBytes);

        // Now actually corrupt it and run integrity check -> atomic CheckAndForgetSlice forgets and deletes it
        using (var fs = File.OpenWrite(path)) fs.SetLength(100);
        var admin = await _app.Admin();
        var job = await ManageApp.Finished(admin, await (await admin.Post("/api/manage/integrity-check", new { clean = false })).Json(HttpStatusCode.Accepted));
        var r = job.GetProperty("result");
        Assert.Equal(1, r.GetProperty("wrong_size").GetInt64());
        Assert.Equal(1024, r.GetProperty("wrong_size_bytes").GetInt64());
        Assert.False(File.Exists(path));
        Assert.Equal(0, store.UsedBytes);
    }

    private sealed class SlowOldVersions(Func<long, List<OldObjects>> onFind) : IOldVersions
    {
        public Task<IReadOnlyList<OldObjects>> FindAsync(long unusedSince, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OldObjects>>(onFind(unusedSince));

        public Task<long> AfterAsync(CancellationToken ct) => Task.FromResult(0L);
    }

    private sealed class TidyTestApp(int cdnPort, string dir, Func<IServiceProvider, long, List<OldObjects>> onFind) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("GAMESTASH_DATA_DIR", Path.Combine(dir, "data"));
            builder.UseSetting("GAMESTASH_CACHE_DIR", Path.Combine(dir, "cache"));
            builder.UseSetting("GAMESTASH_WEB_DIR", Path.Combine(dir, "no-web"));
            builder.UseSetting("GAMESTASH_UPDATE_CHECK", "false");
            builder.UseSetting("GAMESTASH_CACHE_PORT", "0");
            builder.UseSetting("GAMESTASH_HTTPS_PORT", "0");
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<IUpstreamResolver>(new DummyResolver(cdnPort));
                s.AddSingleton<IOldVersions>(sp => new SlowOldVersions(unusedSince => onFind(sp, unusedSince)));
            });
        }

        private sealed class DummyResolver(int port) : IUpstreamResolver
        {
            public Task<IPEndPoint> ResolveAsync(string host, int _, CancellationToken ct) => Task.FromResult(new IPEndPoint(IPAddress.Loopback, port));
        }
    }

    [Fact]
    public async Task Tidy_flushes_touched_and_skips_objects_accessed_during_manifest_fetch()
    {
        var tidyDir = Path.Combine(Path.GetTempPath(), "gamestash-tests", "tidy-rel-" + Guid.NewGuid().ToString("N"));
        long idGone = 0, idTouchedBefore = 0, idTouchedDuring = 0;
        var findCalls = 0;

        using var app = new TidyTestApp(_cdn.Port, tidyDir, (sp, _) =>
        {
            findCalls++;
            var st = sp.GetRequiredService<CacheStore>();
            // Simulate a PC reading idTouchedDuring while manifest fetches are in flight
            st.FindSlice(idTouchedDuring, 0, touch: true);
            // Verify FlushTouched already ran before FindAsync: idTouchedBefore's DB last_access is fresh now
            using var c = sp.GetRequiredService<Db>().Open();
            var dbAccessBefore = c.ExecuteScalar<long>("SELECT last_access FROM cache_objects WHERE id = @id", new { id = idTouchedBefore });
            var cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Tidy.GraceDays * 86400L;
            var ids = new List<long> { idGone, idTouchedDuring };
            if (dbAccessBefore < cutoff) ids.Add(idTouchedBefore); // should NOT happen because FlushTouched ran first!
            return [new OldObjects("blizzard", "level3.blizzard.com", ids, ids.Count * 512L)];
        });

        try
        {
            var store = app.Services.GetRequiredService<CacheStore>();
            var db = app.Services.GetRequiredService<Db>();
            long Put(string uri)
            {
                var tmp = store.NewTempFile();
                File.WriteAllBytes(tmp, new byte[512]);
                return store.Commit(new ObjectKey("blizzard", uri, "blizzard", "level3.blizzard.com"),
                    new SliceMeta(512, "application/octet-stream", null, null), 0, tmp, 512).ObjectId;
            }

            idGone = Put("/file/old_gone");
            idTouchedBefore = Put("/file/old_touched_before");
            idTouchedDuring = Put("/file/old_touched_during");

            var staleAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (Tidy.GraceDays + 2) * 86400L;
            using (var c = db.Open())
                c.Execute("UPDATE cache_objects SET last_access = @staleAt", new { staleAt });

            // Buffer a touch in memory only (not yet flushed to SQLite) before starting Tidy
            Assert.NotNull(store.FindSlice(idTouchedBefore, 0, touch: true));

            var admin = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
            admin.DefaultRequestHeaders.Add("X-Gamestash", "1");
            (await admin.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).EnsureSuccessStatusCode();

            var job = await ManageApp.Finished(admin, await (await admin.Post("/api/manage/tidy", new { })).Json(HttpStatusCode.Accepted));
            Assert.Equal(1, findCalls);
            Assert.Equal(512, job.GetProperty("result").GetProperty("freed").GetInt64());
            Assert.Equal(1024, store.UsedBytes);

            using (var c = db.Open())
            {
                Assert.Null(c.QuerySingleOrDefault<long?>("SELECT id FROM cache_objects WHERE id = @id", new { id = idGone }));
                Assert.NotNull(c.QuerySingleOrDefault<long?>("SELECT id FROM cache_objects WHERE id = @id", new { id = idTouchedBefore }));
                Assert.NotNull(c.QuerySingleOrDefault<long?>("SELECT id FROM cache_objects WHERE id = @id", new { id = idTouchedDuring }));
            }
            Assert.False(File.Exists(store.PathOf("blizzard", idGone, 0)));
            Assert.True(File.Exists(store.PathOf("blizzard", idTouchedBefore, 0)));
            Assert.True(File.Exists(store.PathOf("blizzard", idTouchedDuring, 0)));
        }
        finally
        {
            try { Directory.Delete(tidyDir, recursive: true); } catch (IOException) { }
        }
    }
}
