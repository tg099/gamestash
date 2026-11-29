using System.Security.Cryptography;
using System.Text;
using Dapper;
using Gamestash.Data;

namespace Gamestash.Prefill;

/// <summary>
/// Keys for scripts and Home Assistant (header X-Api-Key), for game mode only. A key is shown once when
/// created; only its SHA-256 is stored, so a copy of the database can't be used to switch anything.
/// 256 random bits need no slow hash: they can't be guessed.
/// </summary>
public sealed class ApiKeys(Db db, TimeProvider time)
{
    public const string Header = "X-Api-Key";
    private const string Prefix = "gs_";

    public sealed record ApiKey(long Id, string Name, long CreatedAt, long? LastUsedAt);

    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    public IReadOnlyList<ApiKey> List()
    {
        using var c = db.Open();
        return c.Query<ApiKey>("SELECT id AS Id, name AS Name, created_at AS CreatedAt, last_used_at AS LastUsedAt FROM prefill_api_keys ORDER BY id").AsList();
    }

    /// <summary>A new key; the plain key is returned only here.</summary>
    public (ApiKey Key, string Plain) Create(string name, long? createdBy)
    {
        var plain = Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = Now;
        using var c = db.Open();
        var id = c.ExecuteScalar<long>(
            "INSERT INTO prefill_api_keys (name, key_hash, created_by, created_at) VALUES (@name, @hash, @createdBy, @now) RETURNING id",
            new { name, hash = HashOf(plain), createdBy, now });
        return (new ApiKey(id, name, now, null), plain);
    }

    public bool Revoke(long id)
    {
        using var c = db.Open();
        return c.Execute("DELETE FROM prefill_api_keys WHERE id = @id", new { id }) > 0;
    }

    /// <summary>The key a request carries, if it is a valid one.</summary>
    public ApiKey? Verify(string? plain)
    {
        if (string.IsNullOrEmpty(plain) || !plain.StartsWith(Prefix, StringComparison.Ordinal) || plain.Length > 100) return null;
        using var c = db.Open();
        var key = c.QuerySingleOrDefault<ApiKey>(
            "SELECT id AS Id, name AS Name, created_at AS CreatedAt, last_used_at AS LastUsedAt FROM prefill_api_keys WHERE key_hash = @hash", new { hash = HashOf(plain) });
        if (key is null) return null;
        var now = Now;
        // the list shows when a key was last used; once a minute is precise enough
        if (key.LastUsedAt is null || now - key.LastUsedAt >= 60)
            c.Execute("UPDATE prefill_api_keys SET last_used_at = @now WHERE id = @id", new { now, id = key.Id });
        return key with { LastUsedAt = now };
    }

    private static string HashOf(string plain) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(plain)));
}
