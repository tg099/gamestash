using System.Net;
using System.Text;
using Dapper;
using Gamestash.Data;
using Gamestash.Proxy;
using Gamestash.Tests.Manage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests;

public sealed partial class DatabaseRepairTests : IDisposable
{
    private readonly AppFactory _app = new();
    private readonly Db _db;
    private readonly StringWriter _output = new();

    public DatabaseRepairTests()
    {
        _db = new Db(GamestashConfig.From(new ConfigurationBuilder().Build()) with { DataDir = _app.DataDir });
    }

    public void Dispose() => _app.Dispose();

    private int Repair() => DatabaseRepair.Run(["repair-db"], _app.DataDir, _output, _output);
    private string[] Backups() => Directory.GetFiles(_app.DataDir, "gamestash-before-repair-*.db");

    private SqliteConnection Open(string? file = null)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file ?? _db.Path, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    private void Seed()
    {
        _db.Migrate();
        using var c = _db.Open();
        c.Execute("""
            INSERT INTO cache_objects(ident,uri,service,host,stored_bytes,created_at,last_access,grp)
            VALUES('test','/1','steam','example',1024,1,1,'test');
            """);
        c.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
        SqliteConnection.ClearPool(c);
    }

    // One entry in a leaf page. Break its cell pointer without changing the table or other indexes.
    private void Damage(string name)
    {
        long offset;
        using (var c = Open())
        {
            var root = c.ExecuteScalar<long>("SELECT rootpage FROM sqlite_schema WHERE name=@name", new { name });
            offset = (root - 1) * c.ExecuteScalar<long>("PRAGMA page_size");
        }
        using var f = File.Open(_db.Path, FileMode.Open, FileAccess.ReadWrite);
        f.Position = offset;
        Assert.Contains(f.ReadByte(), new[] { 10, 13 });
        f.Position = offset + 8;
        f.Write([0, 1]);
    }

    [Fact]
    public async Task Corrupt_cache_indexes_preserve_summary_and_settings_and_fail_health_immediately()
    {
        Seed();
        Damage("cache_objects_service");
        Damage("cache_objects_group");
        // Simulate damage that escaped the startup check.
        File.WriteAllText(_db.Path + ".clean", "");
        using var c = _app.Browser();
        await (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();
        await (await c.GetAsync("/api/health")).Json();
        var summary = await (await c.GetAsync("/api/cache/summary")).Json();
        Assert.True(summary.GetProperty("database_corrupt").GetBoolean());
        Assert.Equal(1024, summary.GetProperty("used_bytes").GetInt64());
        Assert.Equal("database_corrupt", await (await c.GetAsync("/api/manage/storage")).Error(HttpStatusCode.ServiceUnavailable));
        await (await c.GetAsync("/api/manage/settings")).Json();
        var health = await (await c.GetAsync("/api/health")).Json(HttpStatusCode.ServiceUnavailable);
        Assert.Equal("error", health.GetProperty("checks").GetProperty("database").GetString());
    }

    [Fact]
    public void Rebuilds_indexes_and_preserves_a_private_snapshot_including_committed_wal_data()
    {
        Seed();
        Damage("cache_objects_service");
        Damage("cache_objects_group");
        using var writer = Open();
        writer.Execute("INSERT INTO settings VALUES ('new','from-wal')");
        Assert.True(new FileInfo(_db.Path + "-wal").Length > 0);
        Assert.True(Repair() == 0, _output.ToString());
        var backup = Assert.Single(Backups());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(backup));
        using var before = Open(backup);
        Assert.Equal("from-wal", before.ExecuteScalar<string>("SELECT value FROM settings WHERE key='new'"));
        Assert.Equal(11, Assert.Throws<SqliteException>(() => before.Query<long>("SELECT SUM(stored_bytes) FROM cache_objects INDEXED BY cache_objects_service GROUP BY service")).SqliteErrorCode);
        Assert.Equal("ok", writer.QuerySingle<string>("PRAGMA integrity_check"));
        Assert.Equal("from-wal", writer.ExecuteScalar<string>("SELECT value FROM settings WHERE key='new'"));
        Assert.Equal(1024, writer.ExecuteScalar<long>("SELECT SUM(stored_bytes) FROM cache_objects GROUP BY service,grp"));
        Assert.Equal(0, Repair());
        Assert.Single(Backups());
        Assert.Empty(Directory.GetFiles(_app.DataDir, "*.trial*"));
    }

    [Fact]
    public void Missing_or_healthy_database_is_never_rebuilt()
    {
        Assert.Equal(1, Repair());
        Assert.False(File.Exists(_db.Path));
        Seed();
        Assert.Equal(0, Repair());
        Assert.Empty(Backups());
    }

    [Fact]
    public void Does_not_touch_the_original_when_table_damage_prevents_repair()
    {
        Seed();
        Damage("cache_objects");
        var before = File.ReadAllBytes(_db.Path);
        Assert.Equal(1, Repair());
        Assert.Equal(before, File.ReadAllBytes(_db.Path));
        Assert.Empty(Directory.GetFiles(_app.DataDir, "*.trial*"));
    }

    [Fact]
    public void Does_not_commit_even_repairable_index_changes_if_foreign_keys_are_broken()
    {
        Seed();
        using (var c = Open())
            c.Execute("PRAGMA foreign_keys=OFF; INSERT INTO cache_slices(object_id,idx,size) VALUES(999,0,1)");
        Damage("cache_objects_group");
        Assert.Equal(1, Repair());
        using var db = Open();
        Assert.NotEmpty(db.Query("PRAGMA foreign_key_check"));
        Assert.Throws<SqliteException>(() => db.Query<long>("SELECT SUM(stored_bytes) FROM cache_objects INDEXED BY cache_objects_group GROUP BY service,grp"));
    }

    [Fact]
    public async Task Upgrade_repairs_both_indexes_before_the_first_request()
    {
        Seed();
        Damage("cache_objects_service");
        Damage("cache_objects_group");
        using var c = _app.Browser();
        await (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();
        var summary = await (await c.GetAsync("/api/cache/summary")).Json();
        Assert.False(summary.GetProperty("database_corrupt").GetBoolean());
        Assert.Equal("steam", summary.GetProperty("services")[0].GetProperty("service").GetString());
        var storage = await (await c.GetAsync("/api/manage/storage")).Json();
        Assert.Equal(1024, storage.GetProperty("platforms")[0].GetProperty("bytes").GetInt64());
        Assert.Single(Backups());
        Assert.Equal(1, Repair()); // the running server owns the directory
        Assert.False(File.Exists(_db.Path + ".repair-failed"));
        await (await c.GetAsync("/api/health")).Json();
    }

    [Fact]
    public void Clean_shutdown_skips_one_check_and_a_crash_forces_the_next_one()
    {
        Seed();
        using (var c = _db.Open())
            c.Execute("INSERT INTO settings VALUES ('last-write','before-shutdown')");
        Assert.True(new FileInfo(_db.Path + "-wal").Length > 0);
        DatabaseRepair.MarkClean(_db, NullLogger.Instance);
        Assert.False(File.Exists(_db.Path + "-wal"));
        DatabaseRepair.BeforeStartup(_db.Path, _output);
        Assert.Empty(_output.ToString());
        Assert.False(File.Exists(_db.Path + ".clean"));
        Damage("cache_objects_group");
        DatabaseRepair.BeforeStartup(_db.Path, _output);
        Assert.Single(Backups());
        DatabaseRepair.BeforeStartup(_db.Path, _output);
        Assert.Single(Backups());
        Assert.Equal("ok", ReadIntegrity());
    }

    [Fact]
    public void A_reported_error_forces_a_check_even_after_a_graceful_stop()
    {
        Seed();
        Damage("cache_objects_service");
        _db.ReportCorruption(new SqliteException("malformed", 11), NullLogger.Instance);
        DatabaseRepair.MarkClean(_db, NullLogger.Instance);
        Assert.False(File.Exists(_db.Path + ".clean"));
        DatabaseRepair.BeforeStartup(_db.Path, _output);
        Assert.Single(Backups());
        Assert.Equal("ok", ReadIntegrity());
    }

    [Fact]
    public void Interrupted_attempt_blocks_automatic_retries_but_allows_manual_recovery()
    {
        Seed();
        Damage("cache_objects_group");
        File.WriteAllText(_db.Path + ".repair-failed", "");
        Assert.Throws<InvalidDataException>(() => DatabaseRepair.BeforeStartup(_db.Path, _output));
        Assert.Empty(Backups());
        Assert.Equal(0, Repair());
        Assert.Single(Backups());
        Assert.False(File.Exists(_db.Path + ".repair-failed"));
        Assert.Equal("ok", ReadIntegrity());
    }

    [Fact]
    public void Failed_attempt_does_not_repeat_and_restoring_a_healthy_database_unblocks_startup()
    {
        Seed();
        var original = File.ReadAllBytes(_db.Path);
        Damage("cache_objects");
        var damaged = File.ReadAllBytes(_db.Path);
        var failure = Record.Exception(() => DatabaseRepair.BeforeStartup(_db.Path, _output));
        Assert.True(failure is SqliteException or InvalidDataException);
        Assert.Single(Backups());
        Assert.Throws<InvalidDataException>(() => DatabaseRepair.BeforeStartup(_db.Path, _output));
        Assert.Single(Backups());
        Assert.Equal(damaged, File.ReadAllBytes(_db.Path));
        File.WriteAllBytes(_db.Path, original);
        DatabaseRepair.BeforeStartup(_db.Path, _output);
        Assert.False(File.Exists(_db.Path + ".repair-failed"));
    }

    [Fact]
    public void Rejects_foreign_or_unreadable_databases_and_invalid_arguments()
    {
        using (var c = Open()) c.Execute("CREATE TABLE unrelated (id INTEGER PRIMARY KEY)");
        Assert.Equal(1, Repair());
        Assert.Equal(2, DatabaseRepair.Run(["repair-db", "force"], _app.DataDir, _output, _output));
        File.WriteAllText(_db.Path, "unreadable");
        Assert.Equal(1, Repair());
        Assert.Equal("unreadable", File.ReadAllText(_db.Path));
        Assert.Empty(Backups());
    }

    [Theory]
    [InlineData(11, true)]
    [InlineData(523, true)] // SQLITE_CORRUPT_SEQUENCE
    [InlineData(779, true)] // SQLITE_CORRUPT_INDEX
    [InlineData(26, true)]
    [InlineData(5, false)] // busy
    [InlineData(13, false)] // full
    [InlineData(778, false)] // write error
    public void Reports_corruption_separately_from_operational_failures(int code, bool corrupt) =>
        Assert.Equal(corrupt, Db.IsCorruption(new SqliteException("test", code)));

    // Simulate table/index disagreement without weakening the schema. Touch just the table leaf,
    // leaving the UNIQUE index convinced that these requests have distinct paths.
    private void OverwriteLeaf(string table, string from, string to)
    {
        var oldBytes = Encoding.UTF8.GetBytes(from);
        var newBytes = Encoding.UTF8.GetBytes(to);
        Assert.Equal(oldBytes.Length, newBytes.Length);
        int pageSize;
        long offset;
        using (var c = Open())
        {
            pageSize = c.ExecuteScalar<int>("PRAGMA page_size");
            offset = (c.ExecuteScalar<long>("SELECT rootpage FROM sqlite_schema WHERE name=@table", new { table }) - 1) * pageSize;
        }
        using var f = File.Open(_db.Path, FileMode.Open, FileAccess.ReadWrite);
        var page = new byte[pageSize];
        f.Position = offset;
        f.ReadExactly(page);
        Assert.Equal(13, page[0]);
        var at = page.AsSpan().IndexOf(oldBytes);
        Assert.True(at >= 0);
        f.Position = offset + at;
        f.Write(newBytes);
    }

    private void SeedConflicts()
    {
        _db.Migrate();
        _db.ClosePool();
        using (var c = Open())
        {
            c.Execute("""
                INSERT INTO cache_objects (id,ident,uri,service,host,total,stored_bytes,slice_count,created_at,last_access,grp,etag)
                VALUES (1,'blizzard','/file/1024','blizzard','cdn',1024,1024,1,1,1,'g','old'),
                       (2,'blizzard','/file/2048','blizzard','cdn',2048,2048,1,1,2,'g','new'),
                       (3,'steam','/file/1024','steam','steam',4,4,1,1,3,'depot','keep'),
                       (4,'blizzard','/File/1024','blizzard','cdn',5,5,1,1,4,'g','case'),
                       (5,'blizzard','/file/4096','blizzard','cdn',4096,0,0,1,5,'g',NULL);
                INSERT INTO cache_slices(object_id,idx,size,file,data_offset)
                VALUES (1,0,1024,NULL,0),(2,0,2048,NULL,0),(3,0,4,'imported',123),(4,0,5,NULL,0);
                INSERT INTO settings VALUES ('unrelated','42'),('cache.removed_at','1');
                INSERT INTO traffic_daily VALUES('2026-01-01','steam',1234,5678);
                """);
        }
        OverwriteLeaf("cache_objects", "/file/2048", "/file/1024");
        OverwriteLeaf("cache_objects", "/file/4096", "/file/1024");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Recovers_conflicting_keys_both_before_and_after_a_failed_033_attempt(bool legacy, bool mixed)
    {
        SeedConflicts();
        if (mixed)
        {
            Damage("cache_objects_service");
            Damage("cache_objects_group");
        }
        using (var c = Open())
        {
            var error = Assert.Throws<SqliteException>(() => c.Execute("REINDEX", commandType: System.Data.CommandType.Text));
            Assert.Equal(19, error.SqliteErrorCode);
            Assert.Contains("cache_objects.ident, cache_objects.uri", error.Message);
        }
        var failed = _db.Path + ".repair-failed";
        if (legacy) File.WriteAllText(failed, "");
        DatabaseRepair.BeforeStartup(_db.Path, _output);
        Assert.False(File.Exists(failed));
        Assert.Contains("3 conflicting objects and 2 slice mappings", _output.ToString());
        using (var snapshot = Open(Assert.Single(Backups())))
        {
            Assert.True(CacheKeyRepair.HasDuplicates(snapshot));
            Assert.Equal(4, snapshot.ExecuteScalar<int>("SELECT COUNT(*) FROM cache_slices"));
        }
        Assert.Equal("ok", ReadIntegrity());
        using (var db = Open())
        {
            Assert.Empty(db.Query("PRAGMA foreign_key_check"));
            Assert.Equal(new long[] { 3, 4 }, db.Query<long>("SELECT id FROM cache_objects ORDER BY id"));
            Assert.Equal(("steam", "/file/1024", "keep", "depot"), db.QuerySingle<(string, string, string, string)>(
                "SELECT ident,uri,etag,grp FROM cache_objects WHERE id=3"));
            Assert.Equal("/File/1024", db.QuerySingle<string>("SELECT uri FROM cache_objects WHERE id=4"));
            Assert.Equal(("imported", 123L), db.QuerySingle<(string, long)>("SELECT file,data_offset FROM cache_slices WHERE object_id=3"));
            Assert.Equal(2, db.ExecuteScalar<int>("SELECT COUNT(*) FROM cache_slices"));
            Assert.Equal("42", db.QuerySingle<string>("SELECT value FROM settings WHERE key='unrelated'"));
            Assert.Equal(1234, db.QuerySingle<int>("SELECT hit_bytes FROM traffic_daily"));
            Assert.True(db.QuerySingle<long>("SELECT CAST(value AS INTEGER) FROM settings WHERE key='cache.removed_at'") > 1);
            Assert.Equal(5, db.QuerySingle<long>("SELECT seq FROM sqlite_sequence WHERE name='cache_objects'"));
        }
        DatabaseRepair.BeforeStartup(_db.Path, _output);
        Assert.Single(Backups());
    }

    [Fact]
    public async Task Repaired_cache_misses_once_then_serves_fresh_bytes_without_overwriting_old_files()
    {
        SeedConflicts();
        var data = Directory.CreateDirectory(Path.Combine(_app.DataDir, "data")).FullName;
        File.Copy(_db.Path, Path.Combine(data, "gamestash.db"));
        File.WriteAllText(Path.Combine(data, "gamestash.db.repair-failed"), "");
        var oldDir = Directory.CreateDirectory(Path.Combine(_app.DataDir, "cache", "blizzard", "01", "00"));
        var oldFile = Path.Combine(oldDir.FullName, "1.0");
        File.WriteAllBytes(oldFile, new byte[1024]);

        await using var cdn = await FakeCdn.StartAsync();
        using var server = new ManageApp(cdn.Port, _app.DataDir);
        using var client = await server.Admin();
        var store = server.Service<CacheStore>();
        Assert.Null(store.Find("blizzard", "/file/1024"));
        Assert.Equal(9, store.UsedBytes);
        Assert.Equal(5, store.OwnUsedBytes);
        Assert.True(store.RemovedAt > 1);
        await (await client.GetAsync("/api/health")).Json();
        await (await client.GetAsync("/api/cache/summary")).Json();
        await (await client.GetAsync("/api/manage/storage")).Json();

        Assert.Equal(1024, await server.Get("level3.blizzard.com", "/file/1024"));
        Assert.Equal(1024, await server.Get("level3.blizzard.com", "/file/1024"));
        Assert.Equal(1, cdn.Requests["/file/1024"]);
        Assert.True(store.Find("blizzard", "/file/1024")!.Id > 5);
        Assert.Equal(FakeCdn.Content(0, 1024), server.Service<CacheFiles>().TryCached("blizzard", "/file/1024", 1024));
        Assert.Equal(new byte[1024], File.ReadAllBytes(oldFile));
    }

    [Fact]
    public void Repair_command_handles_wal_changes_and_all_objects_conflicting()
    {
        SeedConflicts();
        using var writer = Open();
        writer.Execute("""
            DELETE FROM cache_objects WHERE id IN (3,4);
            DELETE FROM cache_slices WHERE object_id IN (3,4);
            INSERT INTO settings VALUES ('last_write','from-wal');
            UPDATE sqlite_sequence SET seq=200 WHERE name='cache_objects';
            """);
        Assert.True(Repair() == 0, _output.ToString());
        Assert.Empty(writer.Query("SELECT * FROM cache_objects"));
        Assert.Empty(writer.Query("SELECT * FROM cache_slices"));
        Assert.Equal(200, writer.QuerySingle<long>("SELECT seq FROM sqlite_sequence WHERE name='cache_objects'"));
        using var before = Open(Assert.Single(Backups()));
        Assert.True(CacheKeyRepair.HasDuplicates(before));
        Assert.Equal("from-wal", before.ExecuteScalar<string>("SELECT value FROM settings WHERE key='last_write'"));
        Assert.Equal("from-wal", writer.ExecuteScalar<string>("SELECT value FROM settings WHERE key='last_write'"));
    }

    [Fact]
    public void Failing_trial_leaves_original_unchanged_and_never_retries_an_old_marker_twice()
    {
        SeedConflicts();
        using (var db = Open())
            db.Execute("PRAGMA foreign_keys=OFF; INSERT INTO sessions VALUES('test',999,1,1,2)");
        File.WriteAllText(_db.Path + ".repair-failed", "");
        var before = File.ReadAllBytes(_db.Path);
        var first = Assert.Throws<InvalidDataException>(() => DatabaseRepair.BeforeStartup(_db.Path, _output));
        Assert.Contains("foreign key in sessions", first.Message);
        Assert.NotEmpty(File.ReadAllBytes(_db.Path + ".repair-failed"));
        var next = Assert.Throws<InvalidDataException>(() => DatabaseRepair.BeforeStartup(_db.Path, _output));
        Assert.Contains("retry blocked", next.Message);
        Assert.Single(Backups());
        Assert.Equal(before, File.ReadAllBytes(_db.Path));
        using var original = Open();
        Assert.True(CacheKeyRepair.HasDuplicates(original));
        Assert.Equal(999, original.QuerySingle<long>("SELECT user_id FROM sessions"));
    }

    [Fact]
    public void A_second_unique_violation_outside_the_cache_is_never_resolved_by_dropping_data()
    {
        SeedConflicts();
        using (var c = Open())
            c.Execute("INSERT INTO settings VALUES ('configA','1'),('configB','2')");
        OverwriteLeaf("settings", "configB", "configA");
        var before = File.ReadAllBytes(_db.Path);
        Assert.Equal(1, Repair());
        Assert.Equal(before, File.ReadAllBytes(_db.Path));
        Assert.Contains("settings.key", _output.ToString());
        using var db = Open();
        Assert.Equal(2, db.ExecuteScalar<int>("SELECT COUNT(*) FROM settings NOT INDEXED WHERE key='configA'"));
        Assert.True(CacheKeyRepair.HasDuplicates(db));
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData(".clean")]
    [InlineData(".repair-failed")]
    public void Missing_database_with_side_files_cannot_silently_restart_setup(string suffix)
    {
        File.WriteAllText(_db.Path + suffix, "");
        Assert.Throws<InvalidDataException>(() => DatabaseRepair.BeforeStartup(_db.Path, _output));
        Assert.True(File.Exists(_db.Path + suffix));
        Assert.False(File.Exists(_db.Path));
    }

    [Fact]
    public async Task A_runtime_database_error_bypasses_cached_bytes_and_stays_unhealthy_until_restart()
    {
        await using var cdn = await FakeCdn.StartAsync();
        using var server = new ProxyApp(cdn.Port);
        var store = server.Service<CacheStore>();
        const string host = "level3.blizzard.com";
        const string path = "/file/1024";
        await server.Get(host, path);
        var meta = store.Find("blizzard", path)!;
        Assert.Single(cdn.Requests);
        using var client = server.CreateClient();
        await (await client.GetAsync("/api/health")).Json();
        store.WriteFailed(new SqliteException("malformed", 11));
        store.WriteWorked();
        Assert.True(server.Service<Db>().Corrupt);
        Assert.Equal(503, (await server.Get(host, "/lancache-heartbeat")).Status);
        await (await client.GetAsync("/api/health")).Json(HttpStatusCode.ServiceUnavailable);
        var req = new UpstreamRequest(new ObjectKey("blizzard", path, "blizzard", host), path, []);
        Assert.IsType<UnstorableSlice>(await server.Service<SliceFetcher>().GetAsync(req, meta, 0));
        Assert.Equal(FakeCdn.Content(0, 1024), (await server.Get(host, path)).Body);
        Assert.Equal(2, cdn.Requests[path]);
    }

    [Fact]
    public void A_clean_marker_cannot_hide_a_truncated_database()
    {
        File.WriteAllBytes(_db.Path, []);
        File.WriteAllText(_db.Path + ".clean", "");
        Assert.Throws<InvalidDataException>(() => DatabaseRepair.BeforeStartup(_db.Path, _output));
        Assert.Empty(File.ReadAllBytes(_db.Path));
        Assert.Empty(Backups());
    }

    [Fact]
    public void Unexpected_cache_triggers_prevent_reloading_the_table()
    {
        SeedConflicts();
        using (var c = Open())
            c.Execute("CREATE TRIGGER unexpected AFTER DELETE ON cache_objects BEGIN DELETE FROM settings; END");
        var before = File.ReadAllBytes(_db.Path);
        Assert.Equal(1, Repair());
        Assert.Contains("schema", _output.ToString());
        Assert.Equal(before, File.ReadAllBytes(_db.Path));
    }

    private string ReadIntegrity()
    {
        using var c = Open();
        return c.QuerySingle<string>("PRAGMA integrity_check");
    }
}
