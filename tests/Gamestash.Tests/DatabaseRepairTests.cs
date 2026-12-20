using System.Net;
using Dapper;
using Gamestash.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests;

public sealed class DatabaseRepairTests : IDisposable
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

    private string ReadIntegrity()
    {
        using var c = Open();
        return c.QuerySingle<string>("PRAGMA integrity_check");
    }
}
