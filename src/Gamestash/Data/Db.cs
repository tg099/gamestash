using Dapper;
using Microsoft.Data.Sqlite;

namespace Gamestash.Data;

/// <summary>
/// SQLite in the data folder. Only management data lives here (users, settings, later the game index);
/// the cached bytes never go through the database.
/// </summary>
public sealed class Db
{
    private readonly string _connectionString;

    static Db()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public Db(GamestashConfig config)
    {
        Directory.CreateDirectory(config.DataDir);
        Path = System.IO.Path.Combine(config.DataDir, "gamestash.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Pooling = true,
            DefaultTimeout = 20,
            ForeignKeys = true,
        }.ToString();
    }

    public string Path { get; }

    // A successful query on another table cannot clear a corruption report. Repair is offline.
    private int _corrupt;
    public bool Corrupt => Volatile.Read(ref _corrupt) != 0;
    public static bool IsCorruption(SqliteException e) => (e.SqliteErrorCode & 0xff) is 11 or 26; // CORRUPT, NOTADB

    public void ReportCorruption(SqliteException e, ILogger log)
    {
        if (Interlocked.Exchange(ref _corrupt, 1) == 0)
            log.LogError(e, "SQLite corruption detected. Stop Gamestash and back up the data folder. The next startup will check the database and attempt index repair.");
    }

    // Closing the last idle handle may checkpoint WAL pages and update the database timestamp.
    internal void ClosePool()
    {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
    }

    public SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        conn.Execute("PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL; PRAGMA temp_store = MEMORY; PRAGMA busy_timeout = 15000;");
        return conn;
    }

    /// <summary>Brings the schema up to date. Each migration runs once, in order, inside a transaction.</summary>
    public void Migrate()
    {
        using var conn = Open();
        conn.Execute("PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;");
        conn.Execute("CREATE TABLE IF NOT EXISTS schema_migrations (id TEXT PRIMARY KEY, applied_at INTEGER NOT NULL)");
        // databases from before named migrations counted steps in user_version
        var legacy = conn.ExecuteScalar<long>("PRAGMA user_version");
        for (var i = 1; i <= legacy; i++)
            conn.Execute("INSERT OR IGNORE INTO schema_migrations (id, applied_at) VALUES (@id, 0)", new { id = $"core-{i:000}" });
        if (legacy > 0) conn.Execute("PRAGMA user_version = 0");

        var applied = conn.Query<string>("SELECT id FROM schema_migrations").ToHashSet();
        var pending = Migrations.All.Where(m => !applied.Contains(m.Id)).ToList();
        if (pending.Count == 0) return;

        // table-rebuilding migrations (e.g. adding AUTOINCREMENT to a referenced parent table) require
        // foreign_keys = OFF outside the transaction so DROP TABLE does not cascade-delete child rows
        conn.Execute("PRAGMA foreign_keys = OFF;");
        try
        {
            foreach (var m in pending)
            {
                using var tx = conn.BeginTransaction();
                conn.Execute(m.Sql, transaction: tx);
                conn.Execute("INSERT INTO schema_migrations (id, applied_at) VALUES (@Id, unixepoch())", m, tx);
                tx.Commit();
            }
        }
        finally
        {
            conn.Execute("PRAGMA foreign_keys = ON;");
        }
    }
}
