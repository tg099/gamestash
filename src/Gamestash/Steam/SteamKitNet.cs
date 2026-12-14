using System.Net.Sockets;
using Gamestash.Proxy;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.CDN;
using SteamKit2.Internal;

namespace Gamestash.Steam;

/// <summary>
/// SteamKit2 under the interfaces of SteamNet.cs. HTTP to Steam's content servers is resolved with the
/// public DNS, like the cache does: the household DNS answers those names with Gamestash itself.
/// </summary>
public sealed class SteamKitNet(IUpstreamResolver resolver, ILoggerFactory logs, Gamestash.Data.Settings? settings = null) : ISteamConnector, ISteamAuth, ICdnProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly Lock _loginIdLock = new();
    private uint? _loginId;

    static SteamKitNet()
    {
        SteamKit2.CDN.Client.RequestTimeout = TimeSpan.FromSeconds(30);
        SteamKit2.CDN.Client.ResponseBodyTimeout = TimeSpan.FromMinutes(5);
    }

    /// <summary>
    /// The login id of this installation. Steam keeps one session per account and login id; a second
    /// program with the same id (a test copy of Gamestash, an old container) replaces the session and
    /// the two push each other out every few seconds. A random id per installation avoids that.
    /// </summary>
    internal uint LoginId
    {
        get
        {
            lock (_loginIdLock)
            {
                if (_loginId is { } id) return id;
                var stored = settings?.Get<uint?>("steam.login_id");
                if (stored is not { } v || v == 0)
                {
                    v = (uint)System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, int.MaxValue);
                    settings?.Set("steam.login_id", v);
                }
                _loginId = v;
                return v;
            }
        }
    }

    internal SteamConfiguration Configuration() => SteamConfiguration.Create(b => b
        .WithConnectionTimeout(Timeout)
        .WithHttpClientFactory(purpose => new HttpClient(Handler())
        {
            Timeout = purpose == HttpClientPurpose.CDN ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(2),
        }));

    internal SocketsHttpHandler Handler() => new()
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = async (context, ct) =>
        {
            var target = await resolver.ResolveAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, ct);
            var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(target, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    public async Task<ISteamSession> ConnectAsync(string accountName, string refreshToken, CancellationToken ct)
    {
        var s = new SteamKitSession(this, logs.CreateLogger<SteamKitSession>());
        try
        {
            await s.LogOnAsync(accountName, refreshToken, ct);
            return s;
        }
        catch
        {
            await s.DisposeAsync();
            throw;
        }
    }

    // ------------------------------------------------------------------ login
    public async Task<IQrLogin> BeginQrAsync(CancellationToken ct)
    {
        var conn = await AnonymousConnection.OpenAsync(this, ct);
        try
        {
            var session = await conn.Client.Authentication.BeginAuthSessionViaQRAsync(Details(null, null, null));
            return new QrLogin(conn, session);
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    public async Task<ICredentialsLogin> BeginCredentialsAsync(string username, string password, ISteamGuard guard, CancellationToken ct)
    {
        var conn = await AnonymousConnection.OpenAsync(this, ct);
        try
        {
            var session = await conn.Client.Authentication.BeginAuthSessionViaCredentialsAsync(Details(username, password, new GuardAdapter(guard)));
            return new CredentialsLogin(conn, session);
        }
        catch (AuthenticationException e)
        {
            conn.Dispose();
            throw new SteamLogonException(e.Result.ToString(), tokenInvalid: false);
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static AuthSessionDetails Details(string? user, string? password, IAuthenticator? authenticator) => new()
    {
        Username = user,
        Password = password,
        IsPersistentSession = true,
        DeviceFriendlyName = "Gamestash",
        Authenticator = authenticator,
    };

    /// <summary>A connection only for the login handshake; closed once the login is done.</summary>
    private sealed class AnonymousConnection : IDisposable
    {
        public SteamClient Client { get; }
        private readonly CallbackManager _manager;
        private readonly CancellationTokenSource _stop = new();
        private Task? _loop;
        private int _disposed;

        private AnonymousConnection(SteamKitNet net)
        {
            Client = new SteamClient(net.Configuration());
            _manager = new CallbackManager(Client);
        }

        public static async Task<AnonymousConnection> OpenAsync(SteamKitNet net, CancellationToken ct)
        {
            var c = new AnonymousConnection(net);
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            c._manager.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult());
            c._manager.Subscribe<SteamClient.DisconnectedCallback>(_ => connected.TrySetException(new SteamLogonException("disconnected", false)));
            var stop = c._stop.Token;
            c._loop = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                    try { await c._manager.RunWaitCallbackAsync(stop); }
                    catch (OperationCanceledException) { }
            });
            c.Client.Connect();
            try
            {
                await connected.Task.WaitAsync(Timeout, ct);
            }
            catch
            {
                c.Dispose();
                throw;
            }
            return c;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _stop.Cancel();
            Client.Disconnect();
            if (_loop is { } loop) _ = loop.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
            else _stop.Dispose();
        }
    }

    private sealed class QrLogin : IQrLogin
    {
        private readonly AnonymousConnection _conn;
        private readonly QrAuthSession _session;
        private readonly CancellationTokenSource _cancel = new();
        private int _disposed;

        public QrLogin(AnonymousConnection conn, QrAuthSession session)
        {
            _conn = conn;
            _session = session;
            session.ChallengeURLChanged = () => UrlChanged?.Invoke(session.ChallengeURL);
            Result = Poll(_cancel.Token);
        }

        public string Url => _session.ChallengeURL;
        public event Action<string>? UrlChanged;
        public Task<SteamLoginResult> Result { get; }

        private async Task<SteamLoginResult> Poll(CancellationToken ct)
        {
            try
            {
                var r = await _session.PollingWaitForResultAsync(ct);
                return new SteamLoginResult(r.AccountName, r.RefreshToken);
            }
            catch (AuthenticationException e)
            {
                throw new SteamLogonException(e.Result.ToString(), false);
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
            _cancel.Cancel();
            _conn.Dispose();
            _ = Result.ContinueWith(_ => _cancel.Dispose(), TaskScheduler.Default);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CredentialsLogin : ICredentialsLogin
    {
        private readonly AnonymousConnection _conn;
        private readonly CredentialsAuthSession _session;
        private readonly CancellationTokenSource _cancel = new();
        private int _disposed;

        public CredentialsLogin(AnonymousConnection conn, CredentialsAuthSession session)
        {
            _conn = conn;
            _session = session;
            Result = Poll(_cancel.Token);
        }

        public Task<SteamLoginResult> Result { get; }

        private async Task<SteamLoginResult> Poll(CancellationToken ct)
        {
            try
            {
                var r = await _session.PollingWaitForResultAsync(ct);
                return new SteamLoginResult(r.AccountName, r.RefreshToken);
            }
            catch (AuthenticationException e)
            {
                throw new SteamLogonException(e.Result.ToString(), false);
            }
        }

        // while Steam waits for the confirmation in the app, a code from the app works as well
        public Task SendCodeAsync(string code, CancellationToken ct) =>
            _session.SendSteamGuardCodeAsync(code, EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceCode);

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
            _cancel.Cancel();
            _conn.Dispose();
            _ = Result.ContinueWith(_ => _cancel.Dispose(), TaskScheduler.Default);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class GuardAdapter(ISteamGuard guard) : IAuthenticator
    {
        public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect) => guard.CodeAsync(null, previousCodeWasIncorrect, CancellationToken.None);
        public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect) => guard.CodeAsync(email, previousCodeWasIncorrect, CancellationToken.None);

        public Task<bool> AcceptDeviceConfirmationAsync()
        {
            guard.ConfirmInApp();
            return Task.FromResult(true);
        }
    }

    // ------------------------------------------------------------------ CDN speed
    public async Task<double?> MeasureAsync(string url, CancellationToken ct)
    {
        using var http = new HttpClient(Handler()) { Timeout = TimeSpan.FromSeconds(30) };
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("Valve/Steam HTTP Client 1.0");
        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) return null;
            var body = await res.Content.ReadAsByteArrayAsync(ct);
            var seconds = Math.Max(started.Elapsed.TotalSeconds, 0.001);
            return body.Length / seconds;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UpstreamException)
        {
            if (ct.IsCancellationRequested) throw;
            return null;
        }
    }
}

/// <summary>One signed-in account over SteamKit2.</summary>
internal sealed class SteamKitSession : ISteamSession
{
    private readonly SteamKitNet _net;
    private readonly ILogger _log;
    private readonly SteamClient _client;
    private readonly CallbackManager _manager;
    private readonly SteamUser _user;
    private readonly SteamApps _apps;
    private readonly SteamContent _content;
    private readonly Player _player;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _calls = new();
    private readonly Task _loop;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, ulong> _appTokens = new();
    private sealed record CachedServers(IReadOnlyCollection<Server> List, DateTimeOffset At);
    private volatile CachedServers? _servers;
    private volatile uint _playingApp;
    private int _disposed;

    public SteamKitSession(SteamKitNet net, ILogger log)
    {
        _net = net;
        _log = log;
        _client = new SteamClient(net.Configuration());
        _manager = new CallbackManager(_client);
        _user = _client.GetHandler<SteamUser>()!;
        _apps = _client.GetHandler<SteamApps>()!;
        _content = _client.GetHandler<SteamContent>()!;
        _player = _client.GetHandler<SteamUnifiedMessages>()!.CreateService<Player>();
        _manager.Subscribe<SteamClient.DisconnectedCallback>(_ =>
        {
            _calls.Cancel();
            _closed.TrySetResult();
        });
        _manager.Subscribe<SteamUser.LoggedOffCallback>(cb =>
        {
            _log.LogInformation("Steam logged the session off: {Result}", cb.Result);
            CloseReason = cb.Result == EResult.LogonSessionReplaced ? "replaced" : cb.Result.ToString();
            _calls.Cancel();
            _client.Disconnect();
        });
        _manager.Subscribe<SteamUser.AccountInfoCallback>(cb => PersonaName = cb.PersonaName);
        _manager.Subscribe<SteamApps.LicenseListCallback>(cb =>
        {
            if (cb.Result != EResult.OK) return;
            Licenses = cb.LicenseList.Select(l => new LicenseInfo(l.PackageID, l.AccessToken, l.OwnerAccountID, new DateTimeOffset(DateTime.SpecifyKind(l.TimeCreated, DateTimeKind.Utc)))).ToList();
            LicensesChanged?.Invoke(Licenses);
        });
        _manager.Subscribe<SteamUser.PlayingSessionStateCallback>(cb => OnPlayingSessionState(cb.PlayingAppID));
        var stop = _stop.Token;
        _loop = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
                try { await _manager.RunWaitCallbackAsync(stop); }
                catch (OperationCanceledException) { }
                catch (Exception e) { _log.LogWarning(e, "Steam callback failed"); }
        });
    }

    public ulong SteamId => _user.SteamID?.ConvertToUInt64() ?? 0;
    public string? PersonaName { get; private set; }
    public Task Closed => _closed.Task;
    public IReadOnlyList<LicenseInfo>? Licenses { get; private set; }
    public event Action<IReadOnlyList<LicenseInfo>>? LicensesChanged;
    public event Action<uint>? PlayingChanged;
    public uint PlayingApp => _playingApp;
    public string? RenewedToken { get; private set; }
    public string? CloseReason { get; private set; }

    /// <summary>Ignores repeat Steam presence updates for the same app so a manual game-mode override sticks.</summary>
    internal bool OnPlayingSessionState(uint appId)
    {
        if (appId == _playingApp) return false;
        _playingApp = appId;
        PlayingChanged?.Invoke(appId);
        return true;
    }

    private CancellationTokenSource LinkCall(CancellationToken ct) => CancellationTokenSource.CreateLinkedTokenSource(ct, _calls.Token);

    internal static bool IsPermanentTokenError(EResult result) =>
        result is EResult.InvalidPassword or EResult.Expired or EResult.Revoked
            or EResult.InvalidSignature or EResult.AccountLogonDenied or EResult.AccountLoginDeniedNeedTwoFactor;

    public async Task LogOnAsync(string accountName, string refreshToken, CancellationToken ct)
    {
        await ConnectAndLogOnAsync(() => _user.LogOn(new SteamUser.LogOnDetails
        {
            Username = accountName,
            AccessToken = refreshToken,
            ShouldRememberPassword = true,
            // an id of its own: Gamestash never pushes the person's Steam client (or another Gamestash) out
            LoginID = _net.LoginId,
        }), ct);
        // refresh tokens last about 200 days; ask for a fresh one on each connect, Steam decides
        try
        {
            using var renewCts = LinkCall(ct);
            var renewed = await _client.Authentication
                .GenerateAccessTokenForAppAsync(_user.SteamID!, refreshToken, allowRenewal: true)
                .WaitAsync(TimeSpan.FromSeconds(15), renewCts.Token);
            if (!string.IsNullOrEmpty(renewed.RefreshToken) && renewed.RefreshToken != refreshToken) RenewedToken = renewed.RefreshToken;
        }
        catch (Exception e) when (e is AuthenticationException or AsyncJobFailedException or TimeoutException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _log.LogDebug(e, "Token renewal failed");
        }
    }

    /// <summary>Anonymous logon: only for the opt-in live check against the real Steam (SteamLiveTests).</summary>
    internal Task LogOnAnonymousAsync(CancellationToken ct) => ConnectAndLogOnAsync(() => _user.LogOnAnonymous(), ct);

    private async Task ConnectAndLogOnAsync(Action logOn, CancellationToken ct)
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loggedOn = new TaskCompletionSource<SteamUser.LoggedOnCallback>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = _manager.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult());
        using var b = _manager.Subscribe<SteamUser.LoggedOnCallback>(cb => loggedOn.TrySetResult(cb));
        using var c = _manager.Subscribe<SteamClient.DisconnectedCallback>(_ =>
        {
            connected.TrySetException(new SteamLogonException("disconnected", false));
            loggedOn.TrySetException(new SteamLogonException("disconnected", false));
        });
        _client.Connect();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        logOn();
        var r = await loggedOn.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        if (r.Result != EResult.OK)
            throw new SteamLogonException(r.Result.ToString(), IsPermanentTokenError(r.Result));
    }

    public async Task<IReadOnlyList<PicsEntry>> AppInfoAsync(IReadOnlyCollection<uint> appIds, CancellationToken ct)
    {
        using var callCts = LinkCall(ct);
        var callCt = callCts.Token;
        var missing = appIds.Where(a => !_appTokens.ContainsKey(a)).ToList();
        if (missing.Count > 0)
        {
            var tokens = await _apps.PICSGetAccessTokens(missing, []).ToTask().WaitAsync(TimeSpan.FromMinutes(1), callCt);
            // Never permanently cache token 0 so newly purchased/shared apps can acquire a real token later.
            foreach (var (a, t) in tokens.AppTokens)
                if (t != 0) _appTokens[a] = t;
        }
        var job = _apps.PICSGetProductInfo(appIds.Select(a => new SteamApps.PICSRequest(a, _appTokens.GetValueOrDefault(a))), []);
        job.Timeout = TimeSpan.FromMinutes(2);
        var set = await job.ToTask().WaitAsync(TimeSpan.FromMinutes(3), callCt);
        var list = new List<PicsEntry>();
        foreach (var r in set.Results ?? [])
            foreach (var (id, info) in r.Apps)
            {
                if (info.MissingToken) _appTokens.TryRemove(id, out _);
                if (await KeyValuesOf(info, callCt) is { } kv)
                    list.Add(new PicsEntry(id, info.ChangeNumber, kv));
            }
        return list;
    }

    public async Task<IReadOnlyList<PicsEntry>> PackageInfoAsync(IReadOnlyCollection<LicenseInfo> packages, CancellationToken ct)
    {
        using var callCts = LinkCall(ct);
        var callCt = callCts.Token;
        var job = _apps.PICSGetProductInfo([], packages.Select(p => new SteamApps.PICSRequest(p.PackageId, p.AccessToken)));
        job.Timeout = TimeSpan.FromMinutes(2);
        var set = await job.ToTask().WaitAsync(TimeSpan.FromMinutes(3), callCt);
        var list = new List<PicsEntry>();
        foreach (var r in set.Results ?? [])
            foreach (var (id, info) in r.Packages)
                if (await KeyValuesOf(info, callCt) is { } kv)
                    list.Add(new PicsEntry(id, info.ChangeNumber, kv));
        return list;
    }

    // large answers come as a link instead of inline
    private async Task<KeyValue?> KeyValuesOf(SteamApps.PICSProductInfoCallback.PICSProductInfo info, CancellationToken ct)
    {
        if (info.MissingToken) return null;
        if (info.UseHttp && info.HttpUri is not null)
        {
            // through the upstream DNS like everything else: the system's resolver may be the LanCache DNS
            using var http = new HttpClient(_net.Handler()) { Timeout = TimeSpan.FromMinutes(1) };
            try
            {
                var bytes = await http.GetByteArrayAsync(info.HttpUri, ct);
                return ParseHttpPicsPayload(bytes);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                _log.LogWarning(e, "HTTP PICS fetch failed for {Id} ({Uri})", info.ID, info.HttpUri);
                return null;
            }
        }
        return info.KeyValues is { Children.Count: > 0 } kv ? kv : null;
    }

    internal static KeyValue? ParseHttpPicsPayload(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        var plain = bytes;
        if (bytes.Length >= 2 && bytes[0] == 0x1f && bytes[1] == 0x8b)
        {
            using var input = new MemoryStream(bytes);
            using var gzip = new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Decompress);
            using var output = new MemoryStream();
            gzip.CopyTo(output);
            plain = output.ToArray();
        }
        var kv = KeyValue.LoadFromString(System.Text.Encoding.UTF8.GetString(plain));
        return kv is { Children.Count: > 0 } ? kv : null;
    }

    public async Task<PicsChanges> ChangesSinceAsync(uint changeNumber, CancellationToken ct)
    {
        using var callCts = LinkCall(ct);
        var r = await _apps.PICSGetChangesSince(changeNumber, true, true).ToTask().WaitAsync(TimeSpan.FromMinutes(1), callCts.Token);
        return new PicsChanges(r.CurrentChangeNumber, r.RequiresFullUpdate || r.RequiresFullAppUpdate, r.AppChanges.Keys.ToList(), r.PackageChanges.Keys.ToList());
    }

    private async Task<IReadOnlyCollection<Server>> ServersAsync(CancellationToken ct)
    {
        if (_servers is { List.Count: > 0 } cached && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromHours(1)) return cached.List;
        var list = await _content.GetServersForSteamPipe().WaitAsync(TimeSpan.FromMinutes(1), ct);
        _servers = new CachedServers(list, DateTimeOffset.UtcNow);
        return list;
    }

    internal static IReadOnlyList<Server> SelectCdnServers(IEnumerable<Server> servers)
    {
        // servers limited to certain apps, Steam China, or proxy-only are no use for a cache
        var valid = servers
            .Where(s => !string.IsNullOrWhiteSpace(s.Host)
                && s.Type is "SteamCache" or "CDN"
                && s.AllowedAppIds.Length == 0
                && !s.SteamChinaOnly
                && !s.UseAsProxy)
            .ToList();

        var httpDirect = valid
            .Where(s => s.Protocol == Server.ConnectionProtocol.HTTP
                && s.Port is 0 or 80
                && (string.IsNullOrEmpty(s.VHost) || string.Equals(s.VHost, s.Host, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var chosen = httpDirect.Count > 0
            ? httpDirect
            : valid.Where(s => s.Protocol == Server.ConnectionProtocol.HTTP && s.Port is 0 or 80).ToList();
        if (chosen.Count == 0) chosen = valid;

        return chosen
            .OrderBy(s => s.Type == "SteamCache" ? 0 : 1)
            .ThenBy(s => s.Load <= 0 && s.WeightedLoad <= 0 ? float.MaxValue : (s.WeightedLoad > 0 ? s.WeightedLoad : s.Load))
            .ThenBy(s => s.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<CdnHost>> CdnHostsAsync(CancellationToken ct)
    {
        using var callCts = LinkCall(ct);
        return SelectCdnServers(await ServersAsync(callCts.Token))
            .Select(s => new CdnHost(
                s.Host!,
                s.Type!,
                s.Load,
                s.WeightedLoad,
                s.VHost,
                s.Port > 0 ? s.Port : (s.Protocol == Server.ConnectionProtocol.HTTPS ? 443 : 80),
                s.Protocol == Server.ConnectionProtocol.HTTPS))
            .DistinctBy(s => s.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<CdnAuthToken?> CdnAuthTokenAsync(uint appId, uint depotId, string host, CancellationToken ct)
    {
        using var callCts = LinkCall(ct);
        var r = await _content.GetCDNAuthToken(appId, depotId, host).WaitAsync(TimeSpan.FromSeconds(30), callCts.Token);
        if (r.Result != EResult.OK || string.IsNullOrEmpty(r.Token)) return null;
        var exp = r.Expiration == default
            ? DateTimeOffset.UtcNow.AddMinutes(5)
            : new DateTimeOffset(DateTime.SpecifyKind(r.Expiration, DateTimeKind.Utc));
        return new CdnAuthToken(r.Token, exp);
    }

    public async Task<DownloadedManifest> ManifestAsync(uint appId, uint depotId, ulong manifestId, string branch, string host, CancellationToken ct)
    {
        using var callCts = LinkCall(ct);
        var callCt = callCts.Token;
        var servers = (await ServersAsync(callCt))
            .Where(s => !string.IsNullOrWhiteSpace(s.Host)
                && s.Type is "SteamCache" or "CDN"
                && s.AllowedAppIds.Length == 0
                && !s.SteamChinaOnly
                && !s.UseAsProxy)
            .OrderBy(s => string.Equals(s.Host, host, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(s => s.Type == "SteamCache" ? 0 : 1)
            .ThenBy(s => s.Load <= 0 && s.WeightedLoad <= 0 ? float.MaxValue : (s.WeightedLoad > 0 ? s.WeightedLoad : s.Load))
            .ThenBy(s => s.Host, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();
        if (servers.Count == 0)
            throw new SteamLogonException("no Steam CDN servers available", false);

        // the request code is valid for a few minutes only: fetched right before the download
        var code = await _content.GetManifestRequestCode(depotId, appId, manifestId, branch).WaitAsync(TimeSpan.FromMinutes(1), callCt);
        if (code == 0)
            throw new SteamLogonException($"no manifest request code for depot {depotId} (app {appId})", false);

        Exception? lastError = null;
        using var cdn = new SteamKit2.CDN.Client(_client);
        foreach (var server in servers)
        {
            callCt.ThrowIfCancellationRequested();
            string? authToken = null;
            if (string.Equals(server.Type, "CDN", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    authToken = (await CdnAuthTokenAsync(appId, depotId, server.Host!, callCt))?.Token;
                }
                catch (Exception e) when (e is not OperationCanceledException || !callCt.IsCancellationRequested)
                {
                    _log.LogDebug(e, "CDN auth token failed for depot {Depot} on {Host}", depotId, server.Host);
                }
            }
            try
            {
                var manifest = await cdn.DownloadManifestAsync(depotId, manifestId, code, server, depotKey: null, proxyServer: null, cdnAuthToken: authToken)
                    .WaitAsync(TimeSpan.FromMinutes(5), callCt);
                return new DownloadedManifest(ChunksOf(manifest), manifest);
            }
            catch (Exception e) when (e is not OperationCanceledException || !callCt.IsCancellationRequested)
            {
                lastError = e;
                _log.LogDebug(e, "Manifest {Manifest} of depot {Depot} failed on {Host}, trying next server", manifestId, depotId, server.Host);
            }
        }
        throw lastError ?? new SteamLogonException($"failed to download manifest {manifestId} of depot {depotId}", false);
    }

    public static ManifestChunks ChunksOf(DepotManifest manifest)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var chunks = new List<ChunkRef>();
        foreach (var f in manifest.Files ?? [])
            foreach (var c in f.Chunks)
            {
                if (c.ChunkID is null) continue;
                var sha = Convert.ToHexStringLower(c.ChunkID);
                if (seen.Add(sha)) chunks.Add(new ChunkRef(sha, c.CompressedLength, c.UncompressedLength));
            }
        return new ManifestChunks(manifest.DepotID, manifest.ManifestGID, chunks);
    }

    public async Task<byte[]> DepotKeyAsync(uint appId, uint depotId, CancellationToken ct)
    {
        using var callCts = LinkCall(ct);
        var r = await _apps.GetDepotDecryptionKey(depotId, appId).ToTask().WaitAsync(TimeSpan.FromMinutes(1), callCts.Token);
        if (r.Result != EResult.OK || r.DepotKey is not { Length: 32 } key)
            throw new SteamLogonException($"no key for depot {depotId}: {r.Result}", false);
        return key;
    }

    public async Task<IReadOnlyList<PlayedGame>> PlayedAsync(CancellationToken ct)
    {
        using var callCts = LinkCall(ct);
        var r = await _player.GetOwnedGames(new CPlayer_GetOwnedGames_Request
        {
            steamid = SteamId,
            include_played_free_games = true,
            include_free_sub = true,
            include_family_licenses = true,
            include_appinfo = false,
        }).ToTask().WaitAsync(TimeSpan.FromMinutes(1), callCts.Token);
        if (r.Result != EResult.OK || r.Body?.games is null) return [];
        return r.Body.games.Select(g => new PlayedGame(
            (uint)g.appid,
            g.rtime_last_played > 0 ? DateTimeOffset.FromUnixTimeSeconds(g.rtime_last_played) : null,
            g.playtime_forever)).ToList();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _calls.Cancel();
        try
        {
            if (_client.IsConnected) _user.LogOff();
            _client.Disconnect();
            await _closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException)
        {
        }
        _stop.Cancel();
        _closed.TrySetResult();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(3));
            _stop.Dispose();
            _calls.Dispose();
        }
        catch (TimeoutException)
        {
            _ = _loop.ContinueWith(_ =>
            {
                _stop.Dispose();
                _calls.Dispose();
            }, TaskScheduler.Default);
        }
    }
}
