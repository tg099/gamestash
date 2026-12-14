using System.Collections.Concurrent;
using Gamestash.Prefill;

namespace Gamestash.Steam;

public enum Connection { Connecting, Connected, Offline, SignInAgain }

/// <summary>What the UI shows per linked account.</summary>
public sealed record ConnectionState(Connection State, string? Error, long Since, long? RetryAt, uint PlayingApp);

/// <summary>
/// Keeps one signed-in Steam connection per linked account. A lost connection comes back with growing
/// pauses (5 s up to 5 min); a token Steam no longer accepts stops the attempts until the person signs
/// in again. While an account plays somewhere, the prefill engine is told (game mode).
/// </summary>
public sealed class SteamAccounts(
    SteamStore store,
    TokenVault vault,
    ISteamConnector connector,
    IGameModeSignals gameMode,
    SteamLibrary library,
    TimeProvider time,
    ILogger<SteamAccounts> log) : BackgroundService
{
    private sealed class Runner
    {
        public required SteamAccount Account;
        public required CancellationTokenSource Stop;
        public readonly Lock PlayGate = new();
        public volatile ConnectionState State = new(Connection.Connecting, null, 0, null, 0);
        public volatile ISteamSession? Session;
        public Task? Loop;
        /// <summary>Since when the account has had no connection (unix seconds), 0 while connected.</summary>
        public long DownSince;
    }

    private readonly ConcurrentDictionary<long, Runner> _runners = new();
    private readonly Lock _runnerGate = new();
    private CancellationToken _stopping = CancellationToken.None;

    /// <summary>A connection is up: the library sync starts from here.</summary>
    public event Func<SteamAccount, ISteamSession, Task>? SessionReady;

    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    public ConnectionState StateOf(long accountId) =>
        _runners.TryGetValue(accountId, out var r) ? r.State : new ConnectionState(Connection.SignInAgain, null, 0, null, 0);

    /// <summary>Since when the account has been without a connection (unix seconds); retries don't reset it. Null while connected.</summary>
    public long? DownSince(long accountId) =>
        _runners.TryGetValue(accountId, out var r) ? (Interlocked.Read(ref r.DownSince) is 0 ? null : Interlocked.Read(ref r.DownSince)) : null;

    /// <summary>All connected sessions with their account.</summary>
    public IReadOnlyList<(SteamAccount Account, ISteamSession Session)> Sessions()
    {
        var list = new List<(SteamAccount, ISteamSession)>();
        foreach (var r in _runners.Values)
            if (r.Session is { } s && r.State.State == Connection.Connected)
                list.Add((r.Account, s));
        return list;
    }

    /// <summary>Connected sessions of accounts that own <paramref name="appId"/> (own licenses before family-shared).</summary>
    public IReadOnlyList<ISteamSession> SessionsFor(uint appId)
    {
        var sessions = Sessions();
        if (sessions.Count == 0) return [];
        var owners = library.Current.OwnersOf(appId);
        if (owners.Count == 0) return [];
        var byAccount = owners.ToDictionary(o => o.AccountId, o => o.Family);
        return sessions
            .Where(s => byAccount.ContainsKey(s.Account.Id))
            .OrderBy(s => byAccount[s.Account.Id] ? 1 : 0)
            .Select(s => s.Session)
            .ToList();
    }

    /// <summary>A connected session, or when <paramref name="appId"/> is given, a connected owner session (never a non-owner fallback).</summary>
    public ISteamSession? SessionFor(uint? appId = null) =>
        appId is { } id ? SessionsFor(id).FirstOrDefault() : Sessions().FirstOrDefault().Session;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        foreach (var a in store.Accounts())
        {
            if (a.TokenInvalid) gameMode.Report($"steam:{a.SteamId}", false, null);
            else Start(a);
        }
        return Task.Delay(Timeout.Infinite, stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await Task.WhenAll(_runners.Keys.ToList().Select(Stop));
    }

    /// <summary>(Re)starts the connection of an account, e.g. right after linking it.</summary>
    public void Start(SteamAccount account)
    {
        var r = new Runner { Account = account, Stop = CancellationTokenSource.CreateLinkedTokenSource(_stopping), DownSince = Now };
        var ct = r.Stop.Token;
        Runner? old;
        lock (_runnerGate)
        {
            _runners.TryRemove(account.Id, out old);
            _runners[account.Id] = r;
            r.Loop = Task.Run(async () =>
            {
                if (old is not null) await StopRunner(old);
                await RunAsync(r, ct);
            });
        }
    }

    public async Task Stop(long accountId)
    {
        Runner? r;
        lock (_runnerGate)
        {
            if (!_runners.TryRemove(accountId, out r)) return;
        }
        await StopRunner(r);
        // unlinked or its user deleted: whatever it reported as playing no longer holds
        gameMode.Report($"steam:{r.Account.SteamId}", false, null);
    }

    /// <summary>Connections of a user's accounts (the user is gone).</summary>
    public Task StopUser(long userId) =>
        Task.WhenAll(_runners.Values.Where(r => r.Account.UserId == userId).Select(r => Stop(r.Account.Id)).ToList());

    /// <summary>Re-evaluates game mode for every connected account after ignore settings changed.</summary>
    public void RefreshGameMode()
    {
        var accounts = store.Accounts().ToDictionary(a => a.Id);
        var ignored = store.GameModeIgnored();
        foreach (var r in _runners.Values)
        {
            lock (r.PlayGate)
            {
                if (r.Session is null || r.State.State != Connection.Connected) continue;
                if (!accounts.TryGetValue(r.Account.Id, out var account))
                {
                    gameMode.Report($"steam:{r.Account.SteamId}", false, null);
                    continue;
                }
                r.Account = account;
                var app = r.State.PlayingApp;
                ReportPlaying(account, app, app != 0 && ignored.Contains(app));
            }
        }
    }

    private void ReportPlaying(SteamAccount account, uint app, bool appIgnored)
    {
        var source = $"steam:{account.SteamId}";
        if (app == 0 || account.IgnoreGameMode || appIgnored)
        {
            gameMode.Report(source, false, null);
            return;
        }
        var name = library.Current.App(app)?.Name ?? $"App {app}";
        gameMode.Report(source, true, name, app.ToString());
    }

    private static async Task StopRunner(Runner r)
    {
        r.Stop.Cancel();
        var completed = true;
        if (r.Loop is not null)
            try { await r.Loop.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { }
            catch (TimeoutException) { completed = false; }
        if (completed) r.Stop.Dispose();
    }

    private async Task RunAsync(Runner r, CancellationToken ct)
    {
        var pause = TimeSpan.FromSeconds(5);
        var source = $"steam:{r.Account.SteamId}";
        while (!ct.IsCancellationRequested)
        {
            r.State = r.State with { State = Connection.Connecting, Since = Now, RetryAt = null };
            var account = store.Account(r.Account.Id);
            if (account is null) return;
            r.Account = account;
            if (vault.Unprotect(account.Token) is not { } token)
            {
                log.LogWarning("Steam token of {Account} can't be read (secret key changed?)", account.AccountName);
                store.SetTokenInvalid(account.Id);
                r.State = new ConnectionState(Connection.SignInAgain, "token_unreadable", Now, null, 0);
                return;
            }

            ISteamSession session;
            try
            {
                session = await connector.ConnectAsync(account.AccountName, token, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (SteamLogonException e) when (e.TokenInvalid)
            {
                log.LogWarning("Steam no longer accepts the sign-in of {Account}: {Error}", account.AccountName, e.Message);
                store.SetTokenInvalid(account.Id);
                r.State = new ConnectionState(Connection.SignInAgain, e.Message, Now, null, 0);
                return;
            }
            catch (Exception e)
            {
                var retry = pause + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 2000));
                log.LogInformation("Steam connection of {Account} failed ({Error}), next try in {Seconds:F0} s", account.AccountName, e.Message, retry.TotalSeconds);
                r.State = new ConnectionState(Connection.Offline, e.Message, Now, Now + (long)retry.TotalSeconds, 0);
                try { await Task.Delay(retry, time, ct); } catch (OperationCanceledException) { return; }
                pause = TimeSpan.FromSeconds(Math.Min(300, pause.TotalSeconds * 2));
                continue;
            }

            var connectedAt = time.GetUtcNow();
            if (session.RenewedToken is { } renewed) store.SetToken(account.Id, vault.Protect(renewed));
            else store.ClearTokenInvalid(account.Id);
            store.SetPersona(account.Id, session.PersonaName);
            r.Session = session;
            r.State = new ConnectionState(Connection.Connected, null, Now, null, 0);
            Interlocked.Exchange(ref r.DownSince, 0);
            log.LogInformation("Steam account {Account} connected", account.AccountName);

            void Playing(uint app)
            {
                lock (r.PlayGate)
                {
                    if (!ReferenceEquals(r.Session, session)) return;
                    r.State = r.State with { PlayingApp = app };
                    var fresh = store.Account(account.Id);
                    if (fresh is null)
                    {
                        gameMode.Report(source, false, null);
                        return;
                    }
                    r.Account = fresh;
                    if (app != 0) store.SetPlayedNow(fresh.Id, app);
                    ReportPlaying(fresh, app, app != 0 && store.IsGameModeIgnored(app));
                }
            }
            session.PlayingChanged += Playing;
            // the state now: game mode is kept across restarts, so a "playing" from before (the server went
            // down mid-game) ends here instead of pausing downloads for good
            Playing(session.PlayingApp);
            try
            {
                if (SessionReady is { } ready)
                    foreach (var h in ready.GetInvocationList().Cast<Func<SteamAccount, ISteamSession, Task>>())
                        _ = RunHandler(h, account, session);
                await session.Closed.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                session.PlayingChanged -= Playing;
                lock (r.PlayGate)
                {
                    r.Session = null;
                    if (r.State.PlayingApp != 0) r.State = r.State with { PlayingApp = 0 };
                    // don't clear game mode if a replacement runner has already connected
                    if (!_runners.TryGetValue(r.Account.Id, out var current) || ReferenceEquals(current, r) || current.Session is null)
                        gameMode.Report(source, false, null);
                }
                Interlocked.Exchange(ref r.DownSince, Now);
                await session.DisposeAsync();
            }
            if (ct.IsCancellationRequested) return;
            // a session that held for a while: back quickly. One that ends right after logon (Steam
            // pushes it out, the network drops) waits longer each time instead of hammering Steam.
            if (time.GetUtcNow() - connectedAt > TimeSpan.FromMinutes(10)) pause = TimeSpan.FromSeconds(5);
            var wait = pause;
            pause = TimeSpan.FromSeconds(Math.Min(300, pause.TotalSeconds * 2));
            var reason = session.CloseReason ?? "disconnected";
            r.State = new ConnectionState(Connection.Offline, reason, Now, Now + (long)wait.TotalSeconds, 0);
            log.LogInformation("Steam account {Account} lost its connection ({Reason}), next try in {Seconds:F0} s", account.AccountName, reason, wait.TotalSeconds);
            try { await Task.Delay(wait, time, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task RunHandler(Func<SteamAccount, ISteamSession, Task> h, SteamAccount a, ISteamSession s)
    {
        try
        {
            await h(a, s);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "Steam sync of {Account} failed", a.AccountName);
        }
    }
}
