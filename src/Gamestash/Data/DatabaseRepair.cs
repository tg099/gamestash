using Dapper;
using Microsoft.Data.Sqlite;

namespace Gamestash.Data;

/// <summary>Offline index repair. Never migrate, replace the database, or change table rows.</summary>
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
        var skip = File.Exists(clean) && !File.Exists(path + ".repair-failed")
            && File.GetLastWriteTimeUtc(clean) >= File.GetLastWriteTimeUtc(path)
            && File.GetLastWriteTimeUtc(clean) >= File.GetLastWriteTimeUtc(path + "-wal");
        File.Delete(clean);
        if (!File.Exists(path) || skip) return;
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

        // Record the attempt BEFORE allocating a backup. Even a crash or a full disk must not
        // lead to another snapshot on every container restart. Manual retries remain possible.
        if (File.Exists(failed))
        {
            if (automatic)
                throw new InvalidDataException("Previous repair failed or was interrupted. Automatic retry blocked.");
        }
        else CreatePrivateFile(failed);
        output.WriteLine("Database damage detected. Testing index repair on a separate copy.");
        var backup = Path.Combine(Path.GetDirectoryName(path)!, $"gamestash-before-repair-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db");
        var partial = backup + ".partial";
        var trial = backup + ".trial";
        try
        {
            CreatePrivateFile(partial);
            using (var snapshot = Open(partial, SqliteOpenMode.ReadWrite))
            {
                snapshot.Execute("PRAGMA synchronous = FULL");
                reader.BackupDatabase(snapshot);
            }

            // Never experiment on the backup. Prove a plain REINDEX is sufficient on a disposable
            // copy first, including when corruption makes integrity_check itself throw.
            File.Copy(partial, trial);
            using var copy = Open(trial, SqliteOpenMode.ReadWrite);
            if (copy.ExecuteScalar<long>("PRAGMA page_count") != reader.ExecuteScalar<long>("PRAGMA page_count") || Healthy(copy))
                throw new InvalidDataException("Could not verify the snapshot.");
            File.Move(partial, backup);
            output.WriteLine($"Pre-repair snapshot (contains the original damage): {backup}");
            using var test = copy.BeginTransaction();
            Rebuild(copy, test);
            test.Commit();
        }
        finally
        {
            File.Delete(trial);
            File.Delete(partial);
        }

        Rebuild(db, tx);
        tx.Commit();
        File.Delete(failed);
        output.WriteLine("Indexes rebuilt. Integrity and foreign key checks passed.");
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
            DataSource = path, Mode = mode, Pooling = false, ForeignKeys = true, DefaultTimeout = 5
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

    private static void Rebuild(SqliteConnection db, SqliteTransaction tx)
    {
        db.Execute("REINDEX", transaction: tx, commandType: System.Data.CommandType.Text);
        if (!Healthy(db, tx))
            throw new InvalidDataException("Rebuilding indexes alone cannot fix this database.");
    }
}
