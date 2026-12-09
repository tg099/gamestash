using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Gamestash.Web;
using QRCoder;

namespace Gamestash.Steam;

/// <summary>
/// Linking a Steam account: one sign-in at a time per Gamestash user, kept in memory. The browser polls
/// the state. Only the refresh token Steam hands out at the end is kept (encrypted); the password is
/// passed to Steam once and forgotten.
/// </summary>
public sealed class SteamLogins(ISteamAuth auth, SteamStore store, TokenVault vault, SteamAccounts accounts, TimeProvider time, ILogger<SteamLogins> log)
{
    public sealed record View(string State, string? Url, IReadOnlyList<string>? Qr, string? Email, bool CodeWrong, string? Error, long? AccountId);

    private sealed class Flow(long userId) : ISteamGuard
    {
        private readonly Lock _cancelLock = new();
        private readonly CancellationTokenSource _cancel = new();
        private bool _disposed;
        private int _cancelled;
        private long _accountId;

        public long UserId { get; } = userId;
        public volatile string State = "starting";
        public volatile string? Url;
        public volatile string? Email;
        public volatile bool CodeWrong;
        public volatile string? Error;
        public long? AccountId
        {
            get => Interlocked.Read(ref _accountId) is > 0 and var id ? id : null;
            set => Interlocked.Exchange(ref _accountId, value ?? 0);
        }
        public long Started;
        public volatile TaskCompletionSource<string>? Code;
        public volatile IAsyncDisposable? Handle;
        public volatile ICredentialsLogin? Credentials;
        public bool IsCancelled => Volatile.Read(ref _cancelled) != 0;

        public Task<string> CodeAsync(string? email, bool previousWrong, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Code = tcs;
            Email = email;
            CodeWrong = previousWrong;
            State = "code";
            CancellationTokenRegistration reg = default;
            var cancelled = false;
            lock (_cancelLock)
            {
                if (_disposed || _cancel.IsCancellationRequested) cancelled = true;
                else reg = _cancel.Token.Register(() => tcs.TrySetCanceled());
            }
            if (cancelled) tcs.TrySetCanceled();
            else _ = tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);
            return tcs.Task;
        }

        public void ConfirmInApp() => State = "confirm";

        public void CancelAndDispose()
        {
            Volatile.Write(ref _cancelled, 1);
            lock (_cancelLock)
            {
                if (_disposed) return;
                _disposed = true;
                _cancel.Cancel();
                _cancel.Dispose();
            }
        }
    }

    private readonly ConcurrentDictionary<long, Flow> _flows = new();
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);
    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    public View? Get(long userId)
    {
        if (!_flows.TryGetValue(userId, out var f)) return null;
        if (Now - f.Started > MaxAge.TotalSeconds && f.State is not ("done" or "failed"))
        {
            _ = CancelAsync(userId);
            return new View("failed", null, null, null, false, "steam_login_expired", null);
        }
        return ViewOf(f);
    }

    private static View ViewOf(Flow f) =>
        new(f.State, f.State == "qr" ? f.Url : null, f.State == "qr" && f.Url is { } u ? Qr(u) : null, f.Email, f.CodeWrong, f.Error, f.AccountId);

    public async Task<View> StartQrAsync(long userId, CancellationToken ct)
    {
        var f = await Replace(userId);
        try
        {
            var qr = await auth.BeginQrAsync(ct);
            if (f.IsCancelled || !_flows.TryGetValue(userId, out var cur) || !ReferenceEquals(cur, f))
            {
                try { await qr.DisposeAsync(); } catch (Exception) { }
                return Get(userId) ?? ViewOf(f);
            }
            f.Handle = qr;
            f.Url = qr.Url;
            qr.UrlChanged += url => f.Url = url;
            f.State = "qr";
            _ = Finish(f, qr.Result);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Fail(f, e);
        }
        return Get(userId) ?? ViewOf(f);
    }

    public async Task<View> StartPasswordAsync(long userId, string? username, string? password, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) throw ApiException.BadRequest("steam_login_input");
        var f = await Replace(userId);
        try
        {
            f.State = "waiting";
            var login = await auth.BeginCredentialsAsync(username.Trim(), password, f, ct);
            if (f.IsCancelled || !_flows.TryGetValue(userId, out var cur) || !ReferenceEquals(cur, f))
            {
                try { await login.DisposeAsync(); } catch (Exception) { }
                return Get(userId) ?? ViewOf(f);
            }
            f.Handle = login;
            f.Credentials = login;
            _ = Finish(f, login.Result);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Fail(f, e);
        }
        // give Steam a moment: a wrong password or the code question usually comes right away
        for (var i = 0; i < 20 && f.State == "waiting"; i++) await Task.Delay(100, ct);
        return Get(userId) ?? ViewOf(f);
    }

    public async Task<View> SendCodeAsync(long userId, string? code, CancellationToken ct)
    {
        if (!_flows.TryGetValue(userId, out var f)) throw ApiException.NotFound();
        code = code?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(code)) throw ApiException.BadRequest("steam_login_input");
        if (f.State == "code" && f.Code is { } waiting)
        {
            f.State = "waiting";
            f.Code = null;
            waiting.TrySetResult(code);
        }
        else if (f.State == "confirm" && f.Credentials is { } c)
        {
            f.State = "waiting";
            try
            {
                await c.SendCodeAsync(code, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                f.CodeWrong = true;
                f.State = "confirm";
                log.LogInformation("Steam Guard code rejected: {Message}", e.Message);
            }
        }
        else throw ApiException.Conflict("steam_login_state");
        for (var i = 0; i < 30 && f.State == "waiting"; i++) await Task.Delay(100, ct);
        return Get(userId) ?? ViewOf(f);
    }

    public async Task CancelAsync(long userId)
    {
        if (_flows.TryRemove(userId, out var f)) await Dispose(f);
    }

    private async Task<Flow> Replace(long userId)
    {
        await CancelAsync(userId);
        var f = new Flow(userId) { Started = Now };
        _flows[userId] = f;
        return f;
    }

    private static async Task Dispose(Flow f)
    {
        f.CancelAndDispose();
        var handle = Interlocked.Exchange(ref f.Handle, null);
        if (handle is not null)
            try { await handle.DisposeAsync(); } catch (Exception) { /* the connection is gone anyway */ }
    }

    private async Task Finish(Flow f, Task<SteamLoginResult> result)
    {
        try
        {
            var r = await result;
            if (f.IsCancelled) return;
            var steamId = SteamIdOf(r.RefreshToken) ?? throw new SteamLogonException("no steam id in token", false);
            var account = store.Link(f.UserId, steamId, r.AccountName, vault.Protect(r.RefreshToken));
            accounts.Start(account);
            f.AccountId = account.Id;
            f.State = "done";
            log.LogInformation("Steam account {Account} linked", r.AccountName);
        }
        catch (ApiException e)
        {
            f.Error = e.Code;
            f.State = "failed";
        }
        catch (Exception e)
        {
            if (f.IsCancelled) return;
            Fail(f, e);
        }
        finally
        {
            f.CancelAndDispose();
            var handle = Interlocked.Exchange(ref f.Handle, null);
            if (handle is not null)
                try { await handle.DisposeAsync(); } catch (Exception) { }
        }
    }

    private void Fail(Flow f, Exception e)
    {
        log.LogInformation("Steam sign-in failed: {Message}", e.Message);
        f.Error = e is SteamLogonException s ? Code(s.Message) : "steam_unreachable";
        f.State = "failed";
    }

    /// <summary>Steam's EResult names turned into the UI's error codes.</summary>
    internal static string Code(string result) => result switch
    {
        "InvalidPassword" or "InvalidLoginAuthCode" or "InvalidName" => "steam_login_password",
        "RateLimitExceeded" or "AccountLoginDeniedThrottle" => "steam_login_throttled",
        "Expired" or "FileNotFound" or "Timeout" => "steam_login_expired",
        "TwoFactorCodeMismatch" or "TwoFactorActivationCodeMismatch" => "steam_login_code",
        _ => "steam_login_failed",
    };

    /// <summary>A refresh token is a JWT; its subject is the SteamID64.</summary>
    internal static ulong? SteamIdOf(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            return doc.RootElement.TryGetProperty("sub", out var sub) && ulong.TryParse(sub.GetString(), out var id) ? id : null;
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The QR code as rows of 0/1, drawn by the browser (always dark on light, so phones read it).</summary>
    internal static IReadOnlyList<string> Qr(string url)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        return data.ModuleMatrix.Select(row => string.Concat(Enumerable.Range(0, row.Length).Select(i => row[i] ? '1' : '0'))).ToList();
    }
}
