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
        // Hold the writer lock from diagnosis through commit. The backup API reads the same
        // committed snapshot (including WAL pages) on a separate connection.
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

        var retryDuplicates = BeginAttempt(failed, automatic, reader);
        output.WriteLine(retryDuplicates
            ? "Duplicate cache keys found after a previous failed repair. Testing recovery on a separate copy."
            : "Database damage detected. Testing repair on a separate copy.");
        var backup = Path.Combine(Path.GetDirectoryName(path)!, $"gamestash-before-repair-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db");
        var partial = backup + ".partial";
        var trial = backup + ".trial";
        CacheKeyRepair.Result? expected;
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
            var duplicates = retryDuplicates || CacheKeyRepair.HasDuplicates(copy);
            using var test = copy.BeginTransaction();
            expected = Rebuild(copy, test, duplicates);
            test.Commit();
        }
        finally
        {
            File.Delete(trial);
            File.Delete(partial);
        }

        var actual = Rebuild(db, tx, expected is not null);
        if (actual != expected)
            throw new InvalidDataException("Repair results differed from the verified copy.");
        tx.Commit();
        File.Delete(failed);
        if (actual is not null)
            output.WriteLine($"Removed {actual.Objects} conflicting objects and {actual.Slices} slice mappings from the active cache. Files were left on disk. Affected URLs will be downloaded again on demand.");
        output.WriteLine("Indexes rebuilt. Integrity and foreign key checks passed.");
    }

    private static bool BeginAttempt(string path, bool automatic, SqliteConnection reader)
    {
        // 0.3.3 left an empty marker on failure. Allow one upgrade retry only when a table scan
        // proves this is the newly supported case. Manual retries are always explicit.
        var marker = new FileInfo(path);
        var retry = automatic && marker.Exists && marker.Length == 0 && CacheKeyRepair.HasDuplicates(reader);
        if (automatic && marker.Exists && !retry)
            throw new InvalidDataException("Previous repair failed or was interrupted. Automatic retry blocked.");

        // Record this attempt before allocating a snapshot, including on an upgrade or manual retry.
        // A killed process or full disk must not cause another backup on every restart.
        if (!marker.Exists) CreatePrivateFile(path);
        using var attempt = File.Open(path, FileMode.Append, FileAccess.Write, FileShare.None);
        if (attempt.Length == 0)
        {
            attempt.Write("cache-keys-v1"u8);
            attempt.Flush(flushToDisk: true);
        }
        return retry;
    }

    private static void CreatePrivateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            // Private, unpooled repair connections only. A cache reload must not cascade to
            // cache_slices. Rebuild explicitly checks all foreign keys before BOTH commits.
            DataSource = path, Mode = mode, Pooling = false, ForeignKeys = false, DefaultTimeout = 5
        }.ToString());
        db.Open();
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

    private static CacheKeyRepair.Result? Rebuild(SqliteConnection db, SqliteTransaction tx, bool duplicates)
    {
        var result = duplicates ? CacheKeyRepair.Rebuild(db, tx) : null;
        db.Execute("REINDEX", transaction: tx, commandType: System.Data.CommandType.Text);
        if (result is not null)
        {
            // Invalidate saved game completeness checks, just like a normal cache eviction.
            db.Execute("""
                INSERT INTO settings(key, value) VALUES (@key, unixepoch())
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """, new { key = Proxy.CacheStore.RemovedKey }, tx);
        }
        if (db.Query<string>("PRAGMA integrity_check", transaction: tx).AsList() is not ["ok"])
            throw new InvalidDataException("Database integrity checks still fail after repair.");
        var broken = db.QueryFirstOrDefault<string>("PRAGMA foreign_key_check", transaction: tx);
        if (broken is not null)
            throw new InvalidDataException($"A foreign key in {broken} is still broken after repair.");
        return result;
    }
}
