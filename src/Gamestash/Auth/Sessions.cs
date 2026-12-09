using System.Security.Cryptography;
using System.Text;
using Dapper;
using Gamestash.Data;
using Gamestash.Users;

namespace Gamestash.Auth;

/// <summary>
/// Opaque session tokens in an HttpOnly cookie. Only their SHA-256 is stored, so a copy of the database
/// can't be used to sign in. Sessions slide: in use, they stay valid; unused for 30 days, they end.
/// </summary>
public sealed class Sessions(Db db, TimeProvider time)
{
    public const string Cookie = "gs_session";
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan TouchEvery = TimeSpan.FromHours(1);

    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    public string Create(long userId)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var now = Now;
        using var c = db.Open();
        c.Execute("DELETE FROM sessions WHERE expires_at <= @now", new { now });
        c.Execute(
            "INSERT INTO sessions (token_hash, user_id, created_at, last_seen_at, expires_at) VALUES (@h, @userId, @now, @now, @exp)",
            new { h = HashOf(token), userId, now, exp = now + (long)Lifetime.TotalSeconds });
        c.Execute("UPDATE users SET last_seen_at = @now WHERE id = @userId", new { userId, now });
        return token;
    }

    public User? Resolve(string token) => Resolve(token, out _);

    public User? Resolve(string token, out bool extended)
    {
        extended = false;
        var now = Now;
        using var c = db.Open();
        var row = c.QuerySingleOrDefault<SessionRow>(
            """
            SELECT s.last_seen_at AS session_seen, u.id, u.username, u.display_name, u.password_hash, u.is_admin,
                   u.must_change_password, u.theme, u.lang, u.accent, u.look, u.created_at, u.last_seen_at
            FROM sessions s JOIN users u ON u.id = s.user_id
            WHERE s.token_hash = @h AND s.expires_at > @now
            """,
            new { h = HashOf(token), now });
        if (row is null) return null;
        if (now - row.SessionSeen >= TouchEvery.TotalSeconds)
        {
            c.Execute(
                "UPDATE sessions SET last_seen_at = @now, expires_at = @exp WHERE token_hash = @h",
                new { h = HashOf(token), now, exp = now + (long)Lifetime.TotalSeconds });
            c.Execute("UPDATE users SET last_seen_at = @now WHERE id = @id", new { id = row.Id, now });
            row.LastSeenAt = now;
            extended = true;
        }
        return row;
    }

    public void Delete(string token)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM sessions WHERE token_hash = @h", new { h = HashOf(token) });
    }

    /// <summary>Signs a user out everywhere, optionally except the session that asked.</summary>
    public void DeleteForUser(long userId, string? keepToken = null)
    {
        using var c = db.Open();
        c.Execute(
            "DELETE FROM sessions WHERE user_id = @userId AND token_hash <> @keep",
            new { userId, keep = keepToken is null ? "" : HashOf(keepToken) });
    }

    private static string HashOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class SessionRow : User
    {
        public long SessionSeen { get; set; }
    }
}
