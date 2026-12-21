using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Gamestash.Notify;
using Gamestash.Prefill;
using Gamestash.Steam;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SteamKit2;

namespace Gamestash.Tests.Steam;

/// <summary>
/// A pretend Steam: product info from the recorded fixtures (changeable), licenses per account, made-up
/// manifests, QR and password logins the test approves. Nothing goes over the network.
/// </summary>
public sealed class FakeSteam : ISteamConnector, ISteamAuth, ICdnProbe
{
    public readonly ConcurrentDictionary<uint, KeyValue> Apps = new();
    public readonly ConcurrentDictionary<uint, List<uint>> Packages = new();
    /// <summary>refresh token → licenses</summary>
    public readonly ConcurrentDictionary<string, List<LicenseInfo>> Licenses = new();
    public readonly ConcurrentDictionary<string, FakeSession> Sessions = new();
    public readonly List<(uint App, uint Depot, ulong Manifest)> ManifestDownloads = [];
    public readonly HashSet<string> InvalidTokens = [];
    public uint ChangeNumber = 1000;
    public List<uint> ChangedApps = [];
    public FakeQr? Qr;

    public FakeSteam()
    {
        foreach (var id in new uint[] { 730, 440, 228980, 1007 }) Apps[id] = Fixtures.Kv($"app_{id}.vdf");
        Packages[100] = [440, 730, 228980];
    }

    public static string Token(ulong steamId)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("{}")}.{B64($"{{\"sub\":\"{steamId}\"}}")}.sig{Guid.NewGuid():N}";
    }

    /// <summary>A new public manifest for a depot, as after a game update; returns the new id.</summary>
    public ulong Bump(uint app, uint depot)
    {
        var gid = Apps[app]["depots"][depot.ToString()]["manifests"]["public"]["gid"];
        var next = ulong.Parse(gid.Value!) + 1;
        gid.Value = next.ToString();
        ChangeNumber++;
        ChangedApps = [app];
        return next;
    }

    /// <summary>A fixed key per depot, so tests can encrypt like Steam does.</summary>
    public static byte[] DepotKey(uint depot) => System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(depot));

    public static ManifestChunks MakeManifest(uint depot, ulong manifest)
    {
        var chunks = Enumerable.Range(0, 3).Select(i =>
            new ChunkRef(Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{depot}:{manifest}:{i}"))), (uint)(1000 * (i + 1)), (uint)(2000 * (i + 1)))).ToList();
        return new ManifestChunks(depot, manifest, chunks);
    }

    public Task<ISteamSession> ConnectAsync(string accountName, string refreshToken, CancellationToken ct)
    {
        if (InvalidTokens.Contains(refreshToken)) throw new SteamLogonException("AccessDenied", tokenInvalid: true);
        var s = new FakeSession(this, SteamLogins.SteamIdOf(refreshToken) ?? 0, accountName, Licenses.GetValueOrDefault(refreshToken) ?? []);
        Sessions[accountName] = s;
        return Task.FromResult<ISteamSession>(s);
    }

    public Task<IQrLogin> BeginQrAsync(CancellationToken ct)
    {
        Qr = new FakeQr();
        return Task.FromResult<IQrLogin>(Qr);
    }

    public Task<ICredentialsLogin> BeginCredentialsAsync(string username, string password, ISteamGuard guard, CancellationToken ct)
    {
        if (password != "richtig") throw new SteamLogonException("InvalidPassword", false);
        return Task.FromResult<ICredentialsLogin>(new FakeCredentials(username, guard));
    }

    public Task<double?> MeasureAsync(string url, CancellationToken ct) =>
        Task.FromResult<double?>(url.Contains("fast", StringComparison.Ordinal) ? 9e6 : 2e6);

    public sealed class FakeQr : IQrLogin
    {
        public readonly TaskCompletionSource<SteamLoginResult> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Url { get; private set; } = "https://s.team/q/1/1111";
        public event Action<string>? UrlChanged;
        public Task<SteamLoginResult> Result => Done.Task;
        public void Rotate() => UrlChanged?.Invoke(Url = "https://s.team/q/1/2222");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeCredentials : ICredentialsLogin
    {
        public FakeCredentials(string user, ISteamGuard guard) => Result = Run(user, guard);
        public Task<SteamLoginResult> Result { get; }

        private static async Task<SteamLoginResult> Run(string user, ISteamGuard guard)
        {
            var code = await guard.CodeAsync("example.com", false, CancellationToken.None);
            while (code != "ABCDE") code = await guard.CodeAsync("example.com", true, CancellationToken.None);
            return new SteamLoginResult(user, Token(76561198000000077));
        }

        public Task SendCodeAsync(string code, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

public sealed class FakeSession(FakeSteam steam, ulong steamId, string name, List<LicenseInfo> licenses) : ISteamSession
{
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ulong SteamId => steamId;
    public string? PersonaName => name + " (Steam)";
    public Task Closed => _closed.Task;
    public IReadOnlyList<LicenseInfo>? Licenses { get; private set; } = licenses;
    public event Action<IReadOnlyList<LicenseInfo>>? LicensesChanged;
    public event Action<uint>? PlayingChanged;
    public uint PlayingApp { get; private set; }
    public string? RenewedToken => null;

    public void Play(uint app)
    {
        PlayingApp = app;
        PlayingChanged?.Invoke(app);
    }
    public void Drop() => _closed.TrySetResult();

    public void Buy(LicenseInfo l)
    {
        Licenses = [.. Licenses!, l];
        LicensesChanged?.Invoke(Licenses);
    }

    public Task<IReadOnlyList<PicsEntry>> AppInfoAsync(IReadOnlyCollection<uint> appIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PicsEntry>>(appIds.Where(steam.Apps.ContainsKey).Select(a => new PicsEntry(a, steam.ChangeNumber, steam.Apps[a])).ToList());

    public Task<IReadOnlyList<PicsEntry>> PackageInfoAsync(IReadOnlyCollection<LicenseInfo> packages, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PicsEntry>>(packages.Where(p => steam.Packages.ContainsKey(p.PackageId)).Select(p =>
        {
            var apps = string.Join(" ", steam.Packages[p.PackageId].Select((a, i) => $"\"{i}\" \"{a}\""));
            return new PicsEntry(p.PackageId, 1, KeyValue.LoadFromString($"\"{p.PackageId}\" {{ \"packageid\" \"{p.PackageId}\" \"appids\" {{ {apps} }} }}")!);
        }).ToList());

    public Task<PicsChanges> ChangesSinceAsync(uint changeNumber, CancellationToken ct) =>
        Task.FromResult(new PicsChanges(steam.ChangeNumber, false, changeNumber < steam.ChangeNumber ? steam.ChangedApps : [], []));

    public Task<IReadOnlyList<CdnHost>> CdnHostsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CdnHost>>([new("slow.steamcontent.example", "CDN", 0), new("fast.steamcontent.example", "SteamCache", 10)]);

    public Task<DownloadedManifest> ManifestAsync(uint appId, uint depotId, ulong manifestId, string branch, string host, CancellationToken ct)
    {
        lock (steam.ManifestDownloads) steam.ManifestDownloads.Add((appId, depotId, manifestId));
        return Task.FromResult(new DownloadedManifest(FakeSteam.MakeManifest(depotId, manifestId), null));
    }

    public Task<byte[]> DepotKeyAsync(uint appId, uint depotId, CancellationToken ct) => Task.FromResult(FakeSteam.DepotKey(depotId));

    public Task<IReadOnlyList<PlayedGame>> PlayedAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PlayedGame>>([new PlayedGame(440, DateTimeOffset.UtcNow.AddDays(-3), 120)]);

    public ValueTask DisposeAsync()
    {
        _closed.TrySetResult();
        return ValueTask.CompletedTask;
    }
}

public sealed class FakeQueue : IPrefillQueue
{
    public readonly List<PrefillJob> Jobs = [];
    public Func<PrefillJob, Task>? BeforeEnqueue { get; set; }

    public async Task<long> EnqueueAsync(PrefillJob job, CancellationToken ct)
    {
        if (BeforeEnqueue is { } before) await before(job).WaitAsync(ct);
        lock (Jobs)
        {
            Jobs.Add(job);
            return Jobs.Count;
        }
    }

    public DateTimeOffset? EstimateFinish(long bytes) => DateTimeOffset.FromUnixTimeSeconds(2_000_000_000 + bytes / 5_000_000);

    public readonly List<(string? Service, string? GameId)> Cancelled = [];

    public event Action<FinishedJob>? JobFinished;

    /// <summary>As if the engine went through a job.</summary>
    public void Finish(FinishedJob job) => JobFinished?.Invoke(job);

    public int Cancel(string? service, string? gameId)
    {
        lock (Jobs) Cancelled.Add((service, gameId));
        return 0;
    }
}

public sealed class FakeSignals : IGameModeSignals, INotifier
{
    public readonly List<(string Source, bool Active, string? Reason, string? GameId)> Reports = [];
    public readonly List<(NoticeKind Kind, string Title)> Notices = [];
    public void Report(string source, bool active, string? reason, string? gameId = null) { lock (Reports) Reports.Add((source, active, reason, gameId)); }
    public void Notify(NoticeKind kind, string title, string message) { lock (Notices) Notices.Add((kind, title)); }
}

/// <summary>A Gamestash wired to the fake Steam and a fake prefill engine.</summary>
/// <param name="dataDir">a data folder to use (and keep): a second instance on it is Gamestash after a restart</param>
/// <param name="realGameMode">keep the real <see cref="GameMode"/> as <see cref="IGameModeSignals"/> so /api/gamemode and /api/prefill see Steam reports</param>
public sealed class SteamApp(string? dataDir = null, bool realGameMode = false) : WebApplicationFactory<Program>
{
    private readonly string _dataDir = dataDir ?? Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
    public FakeSteam Steam { get; } = new();
    public FakeQueue Queue { get; } = new();
    public FakeSignals Signals { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("GAMESTASH_DATA_DIR", _dataDir);
        builder.UseSetting("GAMESTASH_CACHE_DIR", Path.Combine(_dataDir, "cache"));
        builder.UseSetting("GAMESTASH_WEB_DIR", Path.Combine(_dataDir, "no-web"));
        builder.UseSetting("GAMESTASH_UPDATE_CHECK", "false");
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<ISteamConnector>(Steam);
            s.AddSingleton<ISteamAuth>(Steam);
            s.AddSingleton<ICdnProbe>(Steam);
            s.AddSingleton<IPrefillQueue>(Queue);
            if (!realGameMode) s.AddSingleton<IGameModeSignals>(Signals);
            s.AddSingleton<INotifier>(Signals);
        });
    }

    public HttpClient Browser()
    {
        var c = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        c.DefaultRequestHeaders.Add("X-Gamestash", "1");
        return c;
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (dataDir is null) try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { }
    }
}
