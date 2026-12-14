using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Gamestash.Data;
using Gamestash.Proxy;
using Gamestash.Steam;
using Gamestash.Web;

namespace Gamestash.Epic;

public sealed class EpicAccount
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public string AccountId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Token { get; set; } = "";
    public long? RefreshExpires { get; set; }
    public bool TokenInvalid { get; set; }
    public long CreatedAt { get; set; }
    public long? SyncedAt { get; set; }
}

/// <summary>
/// Linked Epic accounts. Signing in happens on Epic's page; the code it shows is exchanged once for a
/// refresh token, stored encrypted (<see cref="TokenVault"/>). Epic renews the refresh token with every
/// use, so Gamestash keeps it alive by using it at least every few hours.
/// </summary>
public sealed partial class EpicAccounts(Db db, TokenVault vault, EpicApi api, TimeProvider time, ILogger<EpicAccounts> log)
{
    private readonly ConcurrentDictionary<long, (string Token, DateTimeOffset Expires)> _access = new();
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    [GeneratedRegex(@"[0-9a-f]{32}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Code();

    public List<EpicAccount> All()
    {
        using var c = db.Open();
        return c.Query<EpicAccount>("SELECT * FROM epic_accounts ORDER BY id").AsList();
    }

    public EpicAccount? Get(long id)
    {
        using var c = db.Open();
        return c.QuerySingleOrDefault<EpicAccount>("SELECT * FROM epic_accounts WHERE id = @id", new { id });
    }

    /// <summary>The code from Epic's page: the JSON as it is, or only the code.</summary>
    public static string? CodeFrom(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var m = Regex.Match(input, "\"authorizationCode\"\\s*:\\s*\"([0-9a-fA-F]{32})\"");
        if (m.Success) return m.Groups[1].Value.ToLowerInvariant();
        var plain = Code().Match(input.Trim());
        return plain.Success && plain.Length == input.Trim().Length ? plain.Value.ToLowerInvariant() : null;
    }

    public async Task<EpicAccount> LinkAsync(long userId, string? input, CancellationToken ct)
    {
        var code = CodeFrom(input) ?? throw ApiException.BadRequest("epic_code_invalid");
        EpicToken t;
        try
        {
            t = await api.ExchangeCodeAsync(code, ct);
        }
        catch (EpicApiException e) when (e.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
        {
            log.LogInformation("Epic sign-in refused: {Code}", e.Code);
            throw ApiException.BadRequest("epic_code_invalid");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UpstreamException && !ct.IsCancellationRequested)
        {
            throw ApiException.Conflict("epic_unreachable");
        }
        await _refresh.WaitAsync(ct);
        try
        {
            using var c = db.Open();
            var id = c.ExecuteScalar<long>(
                """
                INSERT INTO epic_accounts (user_id, account_id, display_name, token, refresh_expires, created_at)
                VALUES (@userId, @AccountId, @DisplayName, @token, @exp, @now)
                ON CONFLICT (account_id) DO UPDATE SET user_id = excluded.user_id, display_name = excluded.display_name,
                    token = excluded.token, refresh_expires = excluded.refresh_expires, token_invalid = 0
                RETURNING id
                """,
                new { userId, t.AccountId, t.DisplayName, token = vault.Protect(t.RefreshToken), exp = t.RefreshExpiresAt?.ToUnixTimeSeconds(), now = Now });
            _access[id] = (t.AccessToken, t.ExpiresAt);
            log.LogInformation("Epic account {Name} linked", t.DisplayName);
            return Get(id)!;
        }
        finally
        {
            _refresh.Release();
        }
    }

    public void Unlink(long id)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM epic_accounts WHERE id = @id", new { id });
        _access.TryRemove(id, out _);
    }

    public void ForgetDeleted()
    {
        var alive = All().Select(a => a.Id).ToHashSet();
        foreach (var id in _access.Keys)
            if (!alive.Contains(id)) _access.TryRemove(id, out _);
    }

    public void Synced(long id)
    {
        using var c = db.Open();
        c.Execute("UPDATE epic_accounts SET synced_at = @now WHERE id = @id", new { id, now = Now });
    }

    /// <summary>
    /// A valid access token, renewed with the refresh token when needed. Null if Epic no longer accepts the
    /// refresh token: the account then has to be signed in again.
    /// </summary>
    public async Task<string?> AccessAsync(EpicAccount a, CancellationToken ct)
    {
        if (a.TokenInvalid) return null;
        if (_access.TryGetValue(a.Id, out var cur) && cur.Expires - time.GetUtcNow() > TimeSpan.FromMinutes(5)) return cur.Token;
        await _refresh.WaitAsync(ct);
        try
        {
            if (_access.TryGetValue(a.Id, out cur) && cur.Expires - time.GetUtcNow() > TimeSpan.FromMinutes(5)) return cur.Token;
            var fresh = Get(a.Id);
            if (fresh is null || fresh.TokenInvalid || vault.Unprotect(fresh.Token) is not { } refresh) return Invalid(a.Id);
            EpicToken t;
            try
            {
                t = await api.RefreshAsync(refresh, ct);
            }
            catch (EpicApiException e) when (e.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            {
                log.LogInformation("Epic account {Name}: sign-in expired ({Code})", a.DisplayName, e.Code);
                return Invalid(a.Id);
            }
            using var c = db.Open();
            c.Execute("UPDATE epic_accounts SET token = @token, refresh_expires = @exp, display_name = @name WHERE id = @id",
                new { id = a.Id, token = vault.Protect(t.RefreshToken), exp = t.RefreshExpiresAt?.ToUnixTimeSeconds(), name = t.DisplayName.Length > 0 ? t.DisplayName : a.DisplayName });
            _access[a.Id] = (t.AccessToken, t.ExpiresAt);
            return t.AccessToken;
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <summary>Drops the cached access token after a 401 so the next <see cref="AccessAsync"/> refreshes it.</summary>
    public void Invalidate(long id, string? failedToken = null)
    {
        if (failedToken is null)
        {
            _access.TryRemove(id, out _);
            return;
        }
        if (_access.TryGetValue(id, out var cur) && cur.Token == failedToken)
            _access.TryRemove(KeyValuePair.Create(id, cur));
    }

    private string? Invalid(long id)
    {
        using var c = db.Open();
        c.Execute("UPDATE epic_accounts SET token_invalid = 1 WHERE id = @id", new { id });
        _access.TryRemove(id, out _);
        return null;
    }

    /// <summary>Play time per app; returns the apps whose time grew since the last look.</summary>
    public void RecordPlaytime(long accountId, IReadOnlyDictionary<string, long> seconds)
    {
        var now = Now;
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var known = c.Query<(string App, long Seconds)>("SELECT app_name, seconds FROM epic_playtime WHERE account_id = @accountId", new { accountId }, tx)
            .ToDictionary(x => x.App, x => x.Seconds);
        foreach (var (app, s) in seconds)
        {
            if (known.TryGetValue(app, out var before) && before == s) continue;
            // the first look only records; a later increase means it was played in between
            var changed = known.ContainsKey(app) ? now : (long?)null;
            c.Execute(
                """
                INSERT INTO epic_playtime (account_id, app_name, seconds, changed_at) VALUES (@accountId, @app, @s, @changed)
                ON CONFLICT (account_id, app_name) DO UPDATE SET seconds = excluded.seconds, changed_at = COALESCE(excluded.changed_at, changed_at)
                """,
                new { accountId, app, s, changed }, tx);
        }
        tx.Commit();
    }

    /// <summary>When each app was last seen being played (by any account).</summary>
    public Dictionary<string, long> LastPlayed()
    {
        using var c = db.Open();
        return c.Query<(string App, long At)>("SELECT app_name, MAX(changed_at) FROM epic_playtime WHERE changed_at IS NOT NULL GROUP BY app_name")
            .ToDictionary(x => x.App, x => x.At, StringComparer.Ordinal);
    }
}
