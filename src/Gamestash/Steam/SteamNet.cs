using SteamKit2;

namespace Gamestash.Steam;

// Everything that talks to Steam sits behind these interfaces: the real implementation uses SteamKit2
// (SteamKitNet.cs), tests use fakes, since nobody can sign in to a real account from a test.

/// <summary>A license of an account. OwnerAccountId differs from the account for Steam Family games.</summary>
public sealed record LicenseInfo(uint PackageId, ulong AccessToken, uint OwnerAccountId, DateTimeOffset Created);

/// <summary>A PICS entry as Steam sent it.</summary>
public sealed record PicsEntry(uint Id, uint ChangeNumber, KeyValue Data);

public sealed record PicsChanges(uint Current, bool FullUpdateNeeded, IReadOnlyList<uint> Apps, IReadOnlyList<uint> Packages);

/// <summary>A Steam content server.</summary>
public sealed record CdnHost(string Host, string Type, int Load, double WeightedLoad = 0, string? VHost = null, int Port = 80, bool Https = false);

/// <summary>A CDN auth token returned by Steam for third-party content servers.</summary>
public sealed record CdnAuthToken(string Token, DateTimeOffset ExpiresAt);

/// <summary>One chunk as Steam clients request it: /depot/{depot}/chunk/{sha}.</summary>
public readonly record struct ChunkRef(string Sha, uint Compressed, uint Uncompressed);

/// <summary>A depot manifest reduced to what the cache needs: its chunks, each once.</summary>
public sealed record ManifestChunks(uint DepotId, ulong ManifestId, IReadOnlyList<ChunkRef> Chunks)
{
    public long Download => Chunks.Sum(c => (long)c.Compressed);
    public long Size => Chunks.Sum(c => (long)c.Uncompressed);
}

/// <summary>A downloaded manifest: the chunk list plus SteamKit's full manifest for later uses.</summary>
public sealed record DownloadedManifest(ManifestChunks Chunks, DepotManifest? Full);

public sealed record PlayedGame(uint AppId, DateTimeOffset? LastPlayed, int Minutes);

/// <summary>Why a logon failed: the token is no longer valid, or something passing.</summary>
public sealed class SteamLogonException(string message, bool tokenInvalid) : Exception(message)
{
    public bool TokenInvalid { get; } = tokenInvalid;
}

/// <summary>A connected, signed-in Steam account.</summary>
public interface ISteamSession : IAsyncDisposable
{
    ulong SteamId { get; }
    string? PersonaName { get; }

    /// <summary>Completes when the connection is lost (or closed).</summary>
    Task Closed { get; }

    /// <summary>The account's licenses; Steam sends them after logon and whenever they change.</summary>
    IReadOnlyList<LicenseInfo>? Licenses { get; }
    event Action<IReadOnlyList<LicenseInfo>>? LicensesChanged;

    /// <summary>The account started (app id) or stopped (0) playing on any PC.</summary>
    event Action<uint>? PlayingChanged;

    /// <summary>What the account plays right now as last reported (0: nothing), also from before anyone listened.</summary>
    uint PlayingApp => 0;

    /// <summary>A new refresh token, if Steam renewed it during logon.</summary>
    string? RenewedToken { get; }

    /// <summary>Why Steam ended the session, once <see cref="Closed"/> completed ("replaced": signed in elsewhere with the same login id).</summary>
    string? CloseReason => null;

    Task<IReadOnlyList<PicsEntry>> AppInfoAsync(IReadOnlyCollection<uint> appIds, CancellationToken ct);
    Task<IReadOnlyList<PicsEntry>> PackageInfoAsync(IReadOnlyCollection<LicenseInfo> packages, CancellationToken ct);
    Task<PicsChanges> ChangesSinceAsync(uint changeNumber, CancellationToken ct);
    Task<IReadOnlyList<CdnHost>> CdnHostsAsync(CancellationToken ct);
    Task<CdnAuthToken?> CdnAuthTokenAsync(uint appId, uint depotId, string host, CancellationToken ct) =>
        Task.FromResult<CdnAuthToken?>(null);
    Task<DownloadedManifest> ManifestAsync(uint appId, uint depotId, ulong manifestId, string branch, string host, CancellationToken ct);
    Task<IReadOnlyList<PlayedGame>> PlayedAsync(CancellationToken ct);

    /// <summary>The AES key of a depot the account owns (to rebuild chunks from a PC's game files).</summary>
    Task<byte[]> DepotKeyAsync(uint appId, uint depotId, CancellationToken ct);
}

/// <summary>Opens sessions.</summary>
public interface ISteamConnector
{
    Task<ISteamSession> ConnectAsync(string accountName, string refreshToken, CancellationToken ct);
}

public sealed record SteamLoginResult(string AccountName, string RefreshToken);

/// <summary>What a credentials login needs from the person while it runs.</summary>
public interface ISteamGuard
{
    /// <param name="email">null: code from the Steam mobile app; else the e-mail domain the code went to</param>
    Task<string> CodeAsync(string? email, bool previousWrong, CancellationToken ct);

    /// <summary>Steam offers a confirmation in the mobile app (a code can still be entered meanwhile).</summary>
    void ConfirmInApp();
}

/// <summary>A QR login: show the URL as a QR code until the Steam app approves it.</summary>
public interface IQrLogin : IAsyncDisposable
{
    string Url { get; }
    event Action<string>? UrlChanged;
    Task<SteamLoginResult> Result { get; }
}

/// <summary>A credentials login; codes typed in later are passed with <see cref="SendCodeAsync"/>.</summary>
public interface ICredentialsLogin : IAsyncDisposable
{
    Task<SteamLoginResult> Result { get; }
    Task SendCodeAsync(string code, CancellationToken ct);
}

public interface ISteamAuth
{
    Task<IQrLogin> BeginQrAsync(CancellationToken ct);
    Task<ICredentialsLogin> BeginCredentialsAsync(string username, string password, ISteamGuard guard, CancellationToken ct);
}

/// <summary>Plain HTTP to content servers (CDN speed test).</summary>
public interface ICdnProbe
{
    /// <summary>Downloads one URL and returns bytes per second, or null on failure.</summary>
    Task<double?> MeasureAsync(string url, CancellationToken ct);
}
