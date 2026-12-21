using Dapper;
using Microsoft.Data.Sqlite;

namespace Gamestash.Data;

/// <summary>Offline repair. Test the same operation on a separate snapshot before committing any changes.</summary>
internal static class DatabaseRepair
{
    public static int Run(string[] args, string dataDir, TextWriter output, TextWriter error)
    {
        if (args is not ["repair-db"])
        {
            error.WriteLine("Usage: dotnet Gamestash.dll repair-db");
            return 2;
        }

        try
        {
            using var lease = LockDirectory(dataDir);
            Check(Path.Combine(dataDir, "gamestash.db"), output, automatic: false);
            return 0;
        }
        catch (Exception e) when (IsFailure(e))
        {
            error.WriteLine($"Database repair failed: {e.Message}");
            error.WriteLine("Stop Gamestash and check permissions and free space. If damage persists, restore a known-good backup.");
            return 1;
        }
    }

    internal static bool IsFailure(Exception e) =>
        e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException;

    // SQLite's writer lock protects against other clients. This separate lease also excludes a
    // running server (even between transactions) and releases automatically after a crash.
    internal static FileStream LockDirectory(string dataDir) =>
        File.Open(Path.Combine(dataDir, "gamestash.db.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal static void BeforeStartup(string path, TextWriter output)
    {
        // A clean marker is consumed before migrations. Older releases, crashes and detected
        // corruption leave no marker, so the next start does a full check.
        var clean = path + ".clean";
        if (!File.Exists(path))
        {
            if (File.Exists(clean) || File.Exists(path + ".repair-failed") || File.Exists(path + "-wal") || File.Exists(path + "-shm"))
                throw new InvalidDataException("gamestash.db is missing but database side files exist. Check the data mount and restore a complete backup.");
            return;
        }
        if (new FileInfo(path).Length == 0)
            throw new InvalidDataException("gamestash.db is empty. Check the data mount and restore a complete backup.");
        var skip = File.Exists(clean) && !File.Exists(path + ".repair-failed")
            && File.GetLastWriteTimeUtc(clean) >= File.GetLastWriteTimeUtc(path)
            && File.GetLastWriteTimeUtc(clean) >= File.GetLastWriteTimeUtc(path + "-wal");
        File.Delete(clean);
        if (skip) return;
        output.WriteLine("Checking the Gamestash database before startup. Large caches can take a while.");
        Check(path, output, automatic: true);
    }

    internal static void MarkClean(Db db, ILogger log)
    {
        try
        {
            db.ClosePool();
            if (!db.Corrupt && File.Exists(db.Path)) CreatePrivateFile(db.Path + ".clean");
        }
        catch (Exception e) when (IsFailure(e))
        {
            if (File.Exists(db.Path))
                log.LogWarning(e, "Could not mark clean shutdown. The database will be checked at next startup.");
        }
    }

    private static void Check(string path, TextWriter output, bool automatic)
    {
        var failed = path + ".repair-failed";
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
            throw new InvalidDataException($"Missing or empty database at {path}.");
        using var db = Open(path, SqliteOpenMode.ReadWrite);
        db.Execute("PRAGMA synchronous = FULL");
        // The backup API reads the same committed snapshot (including WAL pages) while we hold
        // the writer lock. Installing a compacted copy requires upgrading to an exclusive lock.
        using var tx = db.BeginTransaction(deferred: false);
        using var reader = Open(path, SqliteOpenMode.ReadOnly);
        if (reader.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_schema WHERE type='table' AND name IN ('schema_migrations','cache_objects','users')") != 3)
            throw new InvalidDataException("This is not a recognised Gamestash database.");
        if (Healthy(reader))
        {
            File.Delete(failed);
            output.WriteLine("Database passed integrity and foreign key checks. No repair needed.");
            return;
        }

        var pages = CachePageRepair.Find(reader);
        BeginAttempt(failed, automatic, reader, pages.Length > 0);
        output.WriteLine("Database damage detected. Testing repair on a separate copy.");
        var backup = Path.Combine(Path.GetDirectoryName(path)!, $"gamestash-before-repair-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db");
        var partial = backup + ".partial";
        var trial = backup + ".trial";
        CacheKeyRepair.Result? expected;
        var recovered = 0;
        try
        {
            CreatePrivateFile(partial);
            using (var snapshot = Open(partial, SqliteOpenMode.ReadWrite))
            {
                snapshot.Execute("PRAGMA synchronous = FULL");
                reader.BackupDatabase(snapshot);
            }

            // Never experiment on the backup. Even when integrity_check itself throws, test all
            // operations on a disposable copy before touching the original.
            File.Copy(partial, trial);
            using var copy = Open(trial, SqliteOpenMode.ReadWrite);
            if (copy.ExecuteScalar<long>("PRAGMA page_count") != reader.ExecuteScalar<long>("PRAGMA page_count") || Healthy(copy))
                throw new InvalidDataException("Could not verify the snapshot.");
            File.Move(partial, backup);
            output.WriteLine($"Pre-repair snapshot (contains the original damage): {backup}");
            if (pages.Length > 0)
            {
                output.WriteLine($"Checking {pages.Length} unreachable pages against the surviving cache indexes and slices.");
                recovered = CachePageRepair.Stage(copy, backup, trial + ".leaf", pages);
            }
            var duplicates = CacheKeyRepair.HasDuplicates(copy);
            using (var test = copy.BeginTransaction())
            {
                expected = Rebuild(copy, test, duplicates, pages, recovered);
                test.Commit();
            }
            if (recovered > 0)
            {
                // REINDEX cannot reclaim unreachable pages. Compact ONLY the trial database,
                // then validate it again before copying it back via SQLite's transactional API.
                output.WriteLine($"Verified {recovered} detached cache objects. Compacting and checking the trial database.");
                copy.Execute("VACUUM main");
                if (!Healthy(copy) || copy.ExecuteScalar<int>("""
                    SELECT COUNT(*) FROM (SELECT * FROM recovered EXCEPT SELECT * FROM cache_objects)
                    """) != 0)
                    throw new InvalidDataException("Compacted trial failed validation.");
                reader.Close();
                output.WriteLine("Installing verified database using an exclusive SQLite write transaction.");
                InstallVerifiedCopy(db, tx, copy);
            }
        }
        finally
        {
            DeleteScratchDatabase(trial);
            DeleteScratchDatabase(partial);
        }

        if (recovered == 0)
        {
            if (Rebuild(db, tx, expected is not null, [], 0) != expected)
                throw new InvalidDataException("Repair results differed from the verified copy.");
            tx.Commit();
        }
        File.Delete(failed);
        if (recovered > 0)
            output.WriteLine($"Recovered {recovered} cache objects from {pages.Length} detached pages.");
        if (expected is not null)
            output.WriteLine($"Removed {expected.Objects} conflicting objects and {expected.Slices} slice mappings from the active cache. Files were left on disk. Affected URLs will be downloaded again on demand.");
        output.WriteLine("Indexes rebuilt. Integrity and foreign key checks passed.");
    }

    private static void InstallVerifiedCopy(SqliteConnection db, SqliteTransaction tx, SqliteConnection copy)
    {
        // The backup destination must have no active transaction. EXCLUSIVE locking mode retains
        // the file lock after COMMIT. Detect a competing commit during the lock transition on
        // the same connection, before writing even one page of the original.
        var version = db.ExecuteScalar<long>("PRAGMA main.data_version", transaction: tx);
        if (db.ExecuteScalar<string>("PRAGMA main.locking_mode=EXCLUSIVE", transaction: tx) != "exclusive")
            throw new InvalidDataException("Could not request an exclusive lock.");
        tx.Rollback();
        db.Execute("BEGIN EXCLUSIVE; COMMIT;");
        if (db.ExecuteScalar<long>("PRAGMA main.data_version") != version)
            throw new InvalidDataException("Database changed during repair. Stop all writers before retrying.");
        copy.BackupDatabase(db);
        if (!Healthy(db))
            throw new InvalidDataException("Restored database did not pass verification. Keep the pre-repair snapshot.");
    }

    private static void BeginAttempt(string path, bool automatic, SqliteConnection reader, bool detached)
    {
        // Each upgrade gets at most one retry, and only for newly supported damage.
        var marker = new FileInfo(path);
        var oldKeys = marker.Exists && marker.Length == "cache-keys-v1"u8.Length
            && File.ReadAllBytes(path).AsSpan().SequenceEqual("cache-keys-v1"u8);
        if (automatic && marker.Exists)
        {
            var retry = (marker.Length == 0 && (detached || CacheKeyRepair.HasDuplicates(reader)))
                || (oldKeys && detached);
            if (!retry)
                throw new InvalidDataException("Previous repair failed or was interrupted. Automatic retry blocked.");
        }

        // Record this attempt before allocating a snapshot, including on an upgrade or manual retry.
        // A killed process or full disk must not cause another backup on every restart.
        if (!marker.Exists) CreatePrivateFile(path);
        using var attempt = File.Open(path, FileMode.Append, FileAccess.Write, FileShare.None);
        if (attempt.Length == 0 || oldKeys)
        {
            // Append to the previous version so even an interrupted marker update fails closed.
            if (oldKeys) attempt.WriteByte((byte)'\n');
            attempt.Write("cache-pages-v1"u8);
            attempt.Flush(flushToDisk: true);
        }
    }

    internal static void CreatePrivateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
    }

    // Only for this attempt's unique, disposable copies, after all handles have closed.
    // SQLITE_FULL can leave a rollback journal even after SQLite releases the file.
    internal static void DeleteScratchDatabase(string path)
    {
        File.Delete(path);
        File.Delete(path + "-journal");
        File.Delete(path + "-wal");
        File.Delete(path + "-shm");
    }

    internal static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            // Private, unpooled repair connections only. A cache reload must not cascade to
            // cache_slices. Rebuild explicitly checks all foreign keys before BOTH commits.
            DataSource = path, Mode = mode, Pooling = false, ForeignKeys = false, DefaultTimeout = 5
        }.ToString());
        db.Open();
        db.Execute("PRAGMA trusted_schema = OFF");
        return db;
    }

    private static bool Healthy(SqliteConnection db, SqliteTransaction? tx = null)
    {
        try
        {
            return db.Query<string>("PRAGMA integrity_check", transaction: tx).AsList() is ["ok"]
                && db.QueryFirstOrDefault("PRAGMA foreign_key_check", transaction: tx) is null;
        }
        catch (SqliteException e) when (Db.IsCorruption(e))
        {
            return false;
        }
    }

    private static CacheKeyRepair.Result? Rebuild(SqliteConnection db, SqliteTransaction tx, bool duplicates, long[] pages, int recovered)
    {
        var result = duplicates ? CacheKeyRepair.Rebuild(db, tx) : null;
        db.Execute("REINDEX", transaction: tx, commandType: System.Data.CommandType.Text);
        if (recovered > 0 && db.Execute("INSERT INTO cache_objects SELECT * FROM recovered", transaction: tx) != recovered)
            throw new InvalidDataException("Could not restore every detached cache row.");
        if (result is not null || recovered > 0)
        {
            // Invalidate saved game completeness checks, just like a normal cache eviction.
            db.Execute("""
                INSERT INTO settings(key, value) VALUES (@key, unixepoch())
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """, new { key = Proxy.CacheStore.RemovedKey }, tx);
        }
        var messages = db.Query<string>("PRAGMA main.integrity_check", transaction: tx).AsList();
        if (recovered > 0)
            CachePageRepair.RequireOnlyDetachedPages(messages, pages);
        else if (messages is not ["ok"])
            throw new InvalidDataException($"Database integrity checks still fail after repair ({messages.Count} reports).");
        var broken = db.QueryFirstOrDefault<string>("PRAGMA foreign_key_check", transaction: tx);
        if (broken is not null)
            throw new InvalidDataException($"A foreign key in {broken} is still broken after repair.");
        return result;
    }
}
