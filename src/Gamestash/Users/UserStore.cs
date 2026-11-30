using Dapper;
using Gamestash.Data;
using Gamestash.Web;
using Microsoft.Data.Sqlite;

namespace Gamestash.Users;

public sealed class UserStore(Db db, TimeProvider time)
{
    private const string Columns =
        "id, username, display_name, password_hash, is_admin, must_change_password, theme, lang, accent, look, created_at, last_seen_at";

    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    public bool Any()
    {
        using var c = db.Open();
        return c.ExecuteScalar<long>("SELECT EXISTS (SELECT 1 FROM users)") == 1;
    }

    public User? Get(long id)
    {
        using var c = db.Open();
        return c.QuerySingleOrDefault<User>($"SELECT {Columns} FROM users WHERE id = @id", new { id });
    }

    public User? FindByUsername(string username)
    {
        using var c = db.Open();
        return c.QuerySingleOrDefault<User>($"SELECT {Columns} FROM users WHERE username = @username", new { username });
    }

    public IReadOnlyList<User> List()
    {
        using var c = db.Open();
        return c.Query<User>($"SELECT {Columns} FROM users ORDER BY display_name COLLATE NOCASE, id").AsList();
    }

    public long AdminCount()
    {
        using var c = db.Open();
        return c.ExecuteScalar<long>("SELECT COUNT(*) FROM users WHERE is_admin = 1");
    }

    /// <summary>The very first account. Fails if anyone exists already, also when two setups race.</summary>
    public User CreateFirstAdmin(string username, string displayName, string passwordHash)
    {
        using var c = db.Open();
        var id = c.ExecuteScalar<long?>(
            """
            INSERT INTO users (username, display_name, password_hash, is_admin, created_at)
            SELECT @username, @displayName, @passwordHash, 1, @now
            WHERE NOT EXISTS (SELECT 1 FROM users)
            RETURNING id
            """,
            new { username, displayName, passwordHash, now = Now });
        return id is null ? throw ApiException.Conflict("setup_done") : Get(id.Value)!;
    }

    public User Create(string username, string displayName, string passwordHash, bool isAdmin, bool mustChangePassword)
    {
        using var c = db.Open();
        var id = Unique(() => c.ExecuteScalar<long>(
            """
            INSERT INTO users (username, display_name, password_hash, is_admin, must_change_password, created_at)
            VALUES (@username, @displayName, @passwordHash, @isAdmin, @mustChangePassword, @now)
            RETURNING id
            """,
            new { username, displayName, passwordHash, isAdmin, mustChangePassword, now = Now }));
        return Get(id)!;
    }

    public void UpdateProfile(long id, string displayName, string username)
    {
        using var c = db.Open();
        Unique(() => c.Execute(
            "UPDATE users SET display_name = @displayName, username = @username WHERE id = @id",
            new { id, displayName, username }));
    }

    public void UpdateDisplayName(long id, string displayName)
    {
        using var c = db.Open();
        c.Execute("UPDATE users SET display_name = @displayName WHERE id = @id", new { id, displayName });
    }

    public void UpdatePrefs(long id, string? theme, string? lang, string? accent = null, string? look = null)
    {
        using var c = db.Open();
        c.Execute(
            """
            UPDATE users SET theme = COALESCE(@theme, theme), lang = COALESCE(@lang, lang),
                accent = COALESCE(@accent, accent), look = COALESCE(@look, look) WHERE id = @id
            """,
            new { id, theme, lang, accent, look });
    }

    public void SetPassword(long id, string passwordHash, bool mustChange)
    {
        using var c = db.Open();
        c.Execute(
            "UPDATE users SET password_hash = @passwordHash, must_change_password = @mustChange WHERE id = @id",
            new { id, passwordHash, mustChange });
    }

    public void SetAdmin(long id, bool isAdmin)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("UPDATE users SET is_admin = @isAdmin WHERE id = @id", new { id, isAdmin }, tx);
        // checked inside the transaction: two admins demoting each other can't leave nobody in charge
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM users WHERE is_admin = 1", transaction: tx) == 0)
            throw ApiException.Conflict("last_admin");
        tx.Commit();
    }

    public void Delete(long id)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("DELETE FROM users WHERE id = @id", new { id }, tx);
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM users WHERE is_admin = 1", transaction: tx) == 0)
            throw ApiException.Conflict("last_admin");
        tx.Commit();
    }

    private static T Unique<T>(Func<T> write)
    {
        try
        {
            return write();
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19 && e.Message.Contains("users.username"))
        {
            throw ApiException.Conflict("username_taken");
        }
    }
}
