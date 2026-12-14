using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Dapper;
using Gamestash.Data;
using Gamestash.Proxy;
using Gamestash.Steam;
using Gamestash.Web;

namespace Gamestash.Ubisoft;

public sealed class UbisoftAccount
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public string ProfileId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Token { get; set; } = "";
    public bool TokenInvalid { get; set; }
    public long CreatedAt { get; set; }
    public long? SyncedAt { get; set; }
}

/// <summary>What linking answered: the account, or that Ubisoft wants the code of the second factor.</summary>
public sealed record UbisoftLinkResult(UbisoftAccount? Account, string? Pending);

/// <summary>
/// Linked Ubisoft accounts. Signing in takes e-mail and password once (plus the code of the second factor
/// if the account has one); Gamestash keeps only Ubisoft's remember-me ticket, encrypted, and renews the
/// short-lived session ticket with it.
/// </summary>
public sealed class UbisoftAccounts(Db db, TokenVault vault, UbisoftApi api, TimeProvider time, ILogger<UbisoftAccounts> log)
{
    private readonly ConcurrentDictionary<long, UbiSession> _sessions = new();
    private readonly ConcurrentDictionary<string, (long UserId, string Ticket, DateTimeOffset At)> _pending = new();
    private readonly SemaphoreSlim _renew = new(1, 1);
    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    public List<UbisoftAccount> All()
    {
        using var c = db.Open();
        return c.Query<UbisoftAccount>("SELECT * FROM ubisoft_accounts ORDER BY id").AsList();
    }

    public UbisoftAccount? Get(long id)
    {
        using var c = db.Open();
        return c.QuerySingleOrDefault<UbisoftAccount>("SELECT * FROM ubisoft_accounts WHERE id = @id", new { id });
    }

    public async Task<UbisoftLinkResult> LinkAsync(long userId, string? email, string? password, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password)) throw ApiException.BadRequest("input_invalid");
        var login = await Call(() => api.LoginAsync(email.Trim(), password, ct), ct);
        if (login.Session is { } s) return new UbisoftLinkResult(await SaveAsync(userId, s, ct), null);
        // the second factor: the ticket waits here (a few minutes) for the code
        foreach (var (k, v) in _pending)
            if (time.GetUtcNow() - v.At > TimeSpan.FromMinutes(10)) _pending.TryRemove(k, out _);
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _pending[id] = (userId, login.TwoFactorTicket!, time.GetUtcNow());
        return new UbisoftLinkResult(null, id);
    }

    public async Task<UbisoftAccount> ConfirmAsync(long userId, string? pending, string? code, CancellationToken ct)
    {
        var digits = new string((code ?? "").Where(char.IsAsciiDigit).ToArray());
        if (pending is null || !_pending.TryGetValue(pending, out var p) || p.UserId != userId) throw ApiException.BadRequest("ubisoft_expired");
        if (digits.Length is < 4 or > 10) throw ApiException.BadRequest("ubisoft_code_invalid");
        var login = await Call(() => api.TwoFactorAsync(p.Ticket, digits, ct), ct, invalid: "ubisoft_code_invalid");
        _pending.TryRemove(pending, out _);
        return await SaveAsync(userId, login.Session ?? throw ApiException.BadRequest("ubisoft_code_invalid"), ct);
    }

    private static async Task<T> Call<T>(Func<Task<T>> f, CancellationToken ct, string invalid = "ubisoft_login_invalid")
    {
        try
        {
            return await f();
        }
        catch (UbiApiException e) when (e.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw ApiException.BadRequest(invalid);
        }
        catch (Exception e) when (e is HttpRequestException or InvalidDataException or TaskCanceledException or UpstreamException && !ct.IsCancellationRequested)
        {
            throw ApiException.Conflict("ubisoft_unreachable");
        }
    }

    private async Task<UbisoftAccount> SaveAsync(long userId, UbiSession s, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(s.RememberMe)) throw ApiException.Conflict("ubisoft_unreachable");
        await _renew.WaitAsync(ct);
        try
        {
            using var c = db.Open();
            var id = c.ExecuteScalar<long>(
                """
                INSERT INTO ubisoft_accounts (user_id, profile_id, display_name, token, created_at)
                VALUES (@userId, @ProfileId, @Name, @token, @now)
                ON CONFLICT (profile_id) DO UPDATE SET user_id = excluded.user_id, display_name = excluded.display_name,
                    token = excluded.token, token_invalid = 0
                RETURNING id
                """,
                new { userId, s.ProfileId, s.Name, token = vault.Protect(s.RememberMe), now = Now });
            _sessions[id] = s;
            log.LogInformation("Ubisoft account {Name} linked", s.Name);
            return Get(id)!;
        }
        finally
        {
            _renew.Release();
        }
    }

    /// <summary>Drops the cached session ticket after a 401 so the next <see cref="SessionAsync"/> renews it.</summary>
    public void Invalidate(long id, string? failedTicket = null)
    {
        if (failedTicket is null)
        {
            _sessions.TryRemove(id, out _);
            return;
        }
        if (_sessions.TryGetValue(id, out var cur) && cur.Ticket == failedTicket)
            _sessions.TryRemove(KeyValuePair.Create(id, cur));
    }

    public void Unlink(long id)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM ubisoft_accounts WHERE id = @id", new { id });
        _sessions.TryRemove(id, out _);
    }

    public void ForgetDeleted(long userId)
    {
        var alive = All().Select(a => a.Id).ToHashSet();
        foreach (var id in _sessions.Keys)
            if (!alive.Contains(id)) _sessions.TryRemove(id, out _);
        foreach (var (k, v) in _pending)
            if (v.UserId == userId) _pending.TryRemove(k, out _);
    }

    public void Synced(long id)
    {
        using var c = db.Open();
        c.Execute("UPDATE ubisoft_accounts SET synced_at = @now WHERE id = @id", new { id, now = Now });
    }

    /// <summary>A valid session, renewed when needed. Null if Ubisoft no longer accepts the account's ticket: it has to be linked again.</summary>
    public async Task<UbiSession?> SessionAsync(UbisoftAccount a, CancellationToken ct)
    {
        if (a.TokenInvalid) return null;
        bool Good(out UbiSession s) => _sessions.TryGetValue(a.Id, out s!) && s.Expires - time.GetUtcNow() > TimeSpan.FromMinutes(15);
        if (Good(out var cur)) return cur;
        await _renew.WaitAsync(ct);
        try
        {
            if (Good(out cur)) return cur;
            var fresh = Get(a.Id);
            if (fresh is null || fresh.TokenInvalid || vault.Unprotect(fresh.Token) is not { } rm) return Invalid(a.Id);
            UbiSession s;
            try
            {
                s = await api.RenewAsync(rm, ct);
            }
            catch (UbiApiException e) when (e.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                log.LogInformation("Ubisoft account {Name}: sign-in expired ({Code})", a.DisplayName, e.Code);
                return Invalid(a.Id);
            }
            using var c = db.Open();
            c.Execute("UPDATE ubisoft_accounts SET token = @token, display_name = @name WHERE id = @id",
                new { id = a.Id, token = vault.Protect(string.IsNullOrEmpty(s.RememberMe) ? rm : s.RememberMe), name = s.Name.Length > 0 ? s.Name : a.DisplayName });
            _sessions[a.Id] = s;
            return s;
        }
        finally
        {
            _renew.Release();
        }
    }

    private UbiSession? Invalid(long id)
    {
        using var c = db.Open();
        c.Execute("UPDATE ubisoft_accounts SET token_invalid = 1 WHERE id = @id", new { id });
        _sessions.TryRemove(id, out _);
        return null;
    }
}
