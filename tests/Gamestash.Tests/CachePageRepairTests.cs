using System.Buffers.Binary;
using Dapper;
using Gamestash.Data;
using Gamestash.Proxy;
using Gamestash.Tests.Manage;
using Microsoft.Data.Sqlite;

namespace Gamestash.Tests;

public sealed partial class DatabaseRepairTests
{
    // Build synthetic, detached table leaves. Keep the indexes, sequence and slices after
    // inserting new rows, but put the pre-insert table root back and detach the new cells.
    private void DetachLeaves(bool duplicates = false, string? defect = null, int pageSize = 4096)
    {
        using (var c = Open()) c.Execute($"PRAGMA page_size={pageSize}; VACUUM;");
        if (duplicates) SeedConflicts();
        else Seed();
        _db.ClosePool();
        long offset;
        using (var c = Open())
        {
            Assert.Equal(pageSize, c.ExecuteScalar<int>("PRAGMA page_size"));
            offset = (c.ExecuteScalar<long>("SELECT rootpage FROM sqlite_schema WHERE name='cache_objects'") - 1) * pageSize;
        }
        var original = File.ReadAllBytes(_db.Path).AsSpan((int)offset, pageSize).ToArray();
        using (var c = Open())
        {
            c.Execute("""
                INSERT INTO cache_objects (id,ident,uri,service,host,grp,total,stored_bytes,slice_count,created_at,last_access)
                VALUES (80,'steam','/lost-a','steam','cdn','a',17,17,1,1,2),
                       (81,'steam','/lost-b','steam','cdn','b',18,18,1,1,3),
                       (82,'steam','/lost-c','steam','cdn','c',1048583,1048583,2,1,4);
                INSERT INTO cache_slices(object_id,idx,size) VALUES(80,0,17),(81,0,18),(82,0,1048576),(82,1,7);
                UPDATE sqlite_sequence SET seq=123 WHERE name='cache_objects';
                """);
            if (defect == "size") c.Execute("UPDATE cache_slices SET size=1 WHERE object_id=80");
            if (defect == "offset") c.Execute("UPDATE cache_slices SET data_offset=1 WHERE object_id=81");
            if (defect == "index") c.Execute("UPDATE cache_slices SET idx=7 WHERE object_id=81");
            if (defect == "other")
                c.Execute("PRAGMA foreign_keys=OFF; INSERT INTO sessions VALUES('test',999,1,1,2)");
            if (defect == "foreign") c.Execute("UPDATE cache_slices SET file='external' WHERE object_id=80");
            if (defect == "sequence") c.Execute("UPDATE sqlite_sequence SET seq=81 WHERE name='cache_objects'");
        }
        var bytes = File.ReadAllBytes(_db.Path);
        int root = (int)offset;
        int n = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(root + 3));
        Assert.Equal(13, bytes[root]);
        Assert.Equal(n - 3, BinaryPrimitives.ReadUInt16BigEndian(original.AsSpan(3)));

        byte[] Leaf(int first, int count)
        {
            var leaf = new byte[pageSize];
            leaf[0] = 13;
            BinaryPrimitives.WriteUInt16BigEndian(leaf.AsSpan(3), (ushort)count);
            var head = pageSize;
            for (var i = 0; i < count; i++)
            {
                var cell = root + 8 + (first + i) * 2;
                var start = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(cell));
                var end = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(cell - 2));
                head -= end - start;
                bytes.AsSpan(root + start, end - start).CopyTo(leaf.AsSpan(head));
                BinaryPrimitives.WriteUInt16BigEndian(leaf.AsSpan(8 + i * 2), (ushort)head);
            }
            BinaryPrimitives.WriteUInt16BigEndian(leaf.AsSpan(5), (ushort)head);
            return leaf;
        }
        var a = Leaf(n - 3, 2);
        var b = Leaf(n - 1, 1);
        if (defect == "url") a[a.AsSpan().IndexOf("/lost-a"u8) + 6] = (byte)'x';
        if (defect == "kind") b[0] = 10;
        if (defect == "bad cell") b[8] = b[9] = 0;
        if (defect == "duplicate page") b = a;
        original.CopyTo(bytes, root);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(28), bytes.Length / pageSize + 2);
        File.WriteAllBytes(_db.Path, [.. bytes, .. a, .. b]);
    }

    [Theory]
    [InlineData(true, "cache-keys-v1", 4096)]
    [InlineData(true, "", 4096)]
    [InlineData(false, null, 8192)]
    [InlineData(false, "cache-keys-v1", 4096)]
    public void Startup_recovers_only_validated_detached_pages(bool duplicates, string? oldMarker, int pageSize)
    {
        DetachLeaves(duplicates, pageSize: pageSize);
        var failure = _db.Path + ".repair-failed";
        if (oldMarker is not null) File.WriteAllText(failure, oldMarker);
        DatabaseRepair.BeforeStartup(_db.Path, _output);
        Assert.False(File.Exists(failure));
        Assert.Contains("Recovered 3 cache objects from 2 detached pages", _output.ToString());
        using (var backup = Open(Assert.Single(Backups())))
        {
            Assert.Equal(4, backup.Query("PRAGMA foreign_key_check").Count());
            Assert.Equal(2, CachePageRepair.Find(backup).Length);
        }
        using (var c = Open())
        {
            Assert.Equal("ok", c.QuerySingle<string>("PRAGMA integrity_check"));
            Assert.Empty(c.Query("PRAGMA foreign_key_check"));
            Assert.Equal(new[] { "/lost-a", "/lost-b", "/lost-c" },
                c.Query<string>("SELECT uri FROM cache_objects WHERE id>=80 ORDER BY id"));
            Assert.Equal(duplicates ? 5 : 4, c.ExecuteScalar<int>("SELECT COUNT(*) FROM cache_objects"));
            Assert.Equal(1048583, c.ExecuteScalar<int>("SELECT SUM(size) FROM cache_slices WHERE object_id=82"));
            Assert.Equal(123, c.ExecuteScalar<int>("SELECT seq FROM sqlite_sequence WHERE name='cache_objects'"));
            Assert.True(c.ExecuteScalar<int>("SELECT value FROM settings WHERE key='cache.removed_at'") > 1);
        }
        Assert.Equal(0, Repair());
        Assert.Single(Backups());
        Assert.Empty(Directory.GetFiles(_app.DataDir, "*.trial*"));
    }

    [Theory]
    [InlineData("size")]
    [InlineData("offset")]
    [InlineData("index")]
    [InlineData("other")]
    [InlineData("foreign")]
    [InlineData("sequence")]
    [InlineData("url")]
    [InlineData("kind")]
    [InlineData("bad cell")]
    [InlineData("duplicate page")]
    public void Unverified_pages_leave_the_original_untouched_and_block_retries(string defect)
    {
        DetachLeaves(defect: defect);
        File.WriteAllText(_db.Path + ".repair-failed", "cache-keys-v1");
        var before = File.ReadAllBytes(_db.Path);
        var failure = Record.Exception(() => DatabaseRepair.BeforeStartup(_db.Path, _output));
        Assert.True(failure is InvalidDataException or SqliteException, failure?.Message);
        Assert.Equal(before, File.ReadAllBytes(_db.Path));
        var again = Assert.Throws<InvalidDataException>(() => DatabaseRepair.BeforeStartup(_db.Path, _output));
        Assert.Contains("retry blocked", again.Message);
        Assert.Single(Backups());
        Assert.Empty(Directory.GetFiles(_app.DataDir, "*.trial*"));
    }

    [Fact]
    public void Previous_key_repair_is_not_repeated_for_unrelated_damage()
    {
        SeedConflicts();
        File.WriteAllText(_db.Path + ".repair-failed", "cache-keys-v1");
        Assert.Throws<InvalidDataException>(() => DatabaseRepair.BeforeStartup(_db.Path, _output));
        Assert.Empty(Backups());
        Assert.Equal(0, Repair());
    }

    [Fact]
    public void Offline_recovery_keeps_committed_wal_data_and_is_idempotent()
    {
        DetachLeaves();
        // Take an uncheckpointed pair while the writer is idle, then simulate reopening
        // after a crash. Only the WAL contains the most recent setting.
        byte[] main, wal;
        using (var c = Open())
        {
            c.Execute("PRAGMA wal_autocheckpoint=0; INSERT INTO settings VALUES ('late','committed')");
            main = File.ReadAllBytes(_db.Path);
            wal = File.ReadAllBytes(_db.Path + "-wal");
        }
        File.WriteAllBytes(_db.Path, main);
        File.WriteAllBytes(_db.Path + "-wal", wal);
        Assert.Equal(0, Repair());
        Assert.Equal(0, Repair());
        using var snapshot = Open(Assert.Single(Backups()));
        using var repaired = Open();
        foreach (var db in new[] { snapshot, repaired })
            Assert.Equal("committed", db.QuerySingle<string>("SELECT value FROM settings WHERE key='late'"));
        Assert.Equal(4, snapshot.Query("PRAGMA foreign_key_check").Count());
        Assert.Empty(repaired.Query("PRAGMA foreign_key_check"));
        Assert.Equal("ok", repaired.QuerySingle<string>("PRAGMA integrity_check"));
    }

    [Fact]
    public async Task Recovered_slices_are_served_from_disk_after_the_034_upgrade()
    {
        DetachLeaves(duplicates: true);
        var data = Directory.CreateDirectory(Path.Combine(_app.DataDir, "data")).FullName;
        File.Copy(_db.Path, Path.Combine(data, "gamestash.db"));
        File.WriteAllText(Path.Combine(data, "gamestash.db.repair-failed"), "cache-keys-v1");
        var folder = Directory.CreateDirectory(Path.Combine(_app.DataDir, "cache", "steam", "52", "00"));
        var bytes = FakeCdn.Content(0, CacheStore.SliceSize + 7);
        File.WriteAllBytes(Path.Combine(folder.FullName, "82.0"), bytes[..CacheStore.SliceSize]);
        File.WriteAllBytes(Path.Combine(folder.FullName, "82.1"), bytes[CacheStore.SliceSize..]);
        await using var cdn = await FakeCdn.StartAsync();
        using var server = new ManageApp(cdn.Port, _app.DataDir);
        using var client = await server.Admin();
        var dashboard = await (await client.GetAsync("/api/cache/summary")).Json();
        var storage = await (await client.GetAsync("/api/manage/storage")).Json();
        Assert.False(dashboard.GetProperty("database_corrupt").GetBoolean());
        Assert.Equal(bytes.Length + 17 + 18 + 4 + 5, dashboard.GetProperty("used_bytes").GetInt64());
        Assert.Equal(dashboard.GetProperty("used_bytes").GetInt64(), storage.GetProperty("used_bytes").GetInt64());
        Assert.Equal(bytes, server.Service<CacheFiles>().TryCached("steam", "/lost-c", bytes.Length));
        Assert.Equal(bytes.Length, await server.Get("cache.invalid", "/lost-c", ManageApp.Steam));
        Assert.Empty(cdn.Requests);
    }
}
