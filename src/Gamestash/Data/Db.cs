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
            DefaultTimeout = 10,
        }.ToString();
    }

    public string Path { get; }

    public SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        conn.Execute("PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;");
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
        foreach (var m in Migrations.All)
        {
            if (applied.Contains(m.Id)) continue;
            using var tx = conn.BeginTransaction();
            conn.Execute(m.Sql, transaction: tx);
            conn.Execute("INSERT INTO schema_migrations (id, applied_at) VALUES (@Id, unixepoch())", m, tx);
            tx.Commit();
        }
    }
}
