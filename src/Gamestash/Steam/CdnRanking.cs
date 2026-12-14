using System.Collections.Concurrent;
using Gamestash.Data;
using Gamestash.Prefill;

namespace Gamestash.Steam;

/// <summary>
/// Which Steam content server is fastest from this line: once a day the same chunk is downloaded from a
/// few servers (about 1 MB each) and the fastest one goes into the prefill jobs. Real Steam clients pick
/// their own servers; that doesn't matter for the cache, its key is only the path.
/// </summary>
public sealed class CdnRanking(Settings settings, ICdnProbe probe, ManifestStore manifests, TimeProvider time, ILogger<CdnRanking> log, SteamLibrary? library = null)
{
    private const string Key = "steam.cdn";
    private const int MaxHosts = 6;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Whether a Steam CDN server can serve plain HTTP port-80 prefill/probe requests matching PC Host headers.</summary>
    internal static bool IsHttpCompatible(CdnHost h) =>
        !h.Https
        && h.Port is 0 or 80
        && (string.IsNullOrEmpty(h.VHost) || string.Equals(h.VHost, h.Host, StringComparison.OrdinalIgnoreCase));

    public sealed record Ranked(string Host, string Type, double? BytesPerSecond);

    public sealed record State(IReadOnlyList<Ranked> Hosts, long MeasuredAt, string? Sample);

    public State Current => settings.Get<State>(Key) ?? new State([], 0, null);

    /// <summary>The host for prefill items; null until servers are known.</summary>
    public string? Best => Current.Hosts.FirstOrDefault()?.Host;

    public bool Due => Current.MeasuredAt <= 0
        || time.GetUtcNow().ToUnixTimeSeconds() - Current.MeasuredAt > 86400
        || Current.Hosts.Count == 0
        || Current.Hosts.All(h => h.BytesPerSecond is null);

    /// <summary>Fastest first; servers that failed or weren't measured go last, preferring SteamCache and healthy load.</summary>
    public static IReadOnlyList<Ranked> Rank(IEnumerable<(CdnHost Host, double? Speed)> measured) =>
        measured
            .OrderByDescending(m => m.Speed ?? -1)
            .ThenBy(m => m.Host.Type == "SteamCache" ? 0 : 1)
            .ThenBy(m => m.Host.Load <= 0 && m.Host.WeightedLoad <= 0 ? double.MaxValue : (m.Host.WeightedLoad > 0 ? m.Host.WeightedLoad : m.Host.Load))
            .ThenBy(m => m.Host.Host, StringComparer.Ordinal)
            .Select(m => new Ranked(m.Host.Host, m.Host.Type, m.Speed))
            .ToList();

    public async Task<State> MeasureAsync(ISteamSession session, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var hosts = (await session.CdnHostsAsync(ct)).Where(IsHttpCompatible).Take(MaxHosts).ToList();
            var sample = SampleInfo();
            if (sample is null)
            {
                // No manifest chunks on disk yet: remember unmeasured hosts (SteamCache first) so Best works,
                // but keep MeasuredAt = 0 so ranking runs as soon as a sample exists instead of locking for 24 h.
                var unmeasured = Rank(hosts.Select(h => (h, (double?)null)));
                var state = Current.Hosts.Any(h => h.BytesPerSecond is > 0)
                    ? Current with { MeasuredAt = 0, Sample = null }
                    : new State(unmeasured, 0, null);
                if (state.Hosts.Count > 0) settings.Set(Key, state);
                return state;
            }

            var appId = library?.Current.OwnerAppOf(sample.Value.DepotId, 0) ?? 0;
            var results = new List<(CdnHost Host, double? Speed)>(hosts.Count);
            foreach (var h in hosts)
            {
                var urlPath = sample.Value.Path;
                if (appId > 0 && string.Equals(h.Type, "CDN", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var auth = await session.CdnAuthTokenAsync(appId, sample.Value.DepotId, h.Host, ct);
                        if (auth is not null && !string.IsNullOrEmpty(auth.Token))
                            urlPath = SteamCdnPool.AppendToken(urlPath, auth.Token);
                    }
                    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        log.LogDebug(e, "Failed to get CDN auth token while probing {Host} for depot {Depot}", h.Host, sample.Value.DepotId);
                    }
                }
                // one after the other: in parallel they would share the line and all look slow
                var speed = await probe.MeasureAsync($"http://{h.Host}{urlPath}", ct);
                results.Add((h, speed));
            }

            var working = results.Where(r => r.Speed is > 0).ToList();
            if (working.Count == 0)
            {
                // All probes failed: never lock out for 24 h and don't overwrite previously working hosts.
                var fallback = Current.Hosts.Any(h => h.BytesPerSecond is > 0)
                    ? Current with { MeasuredAt = 0 }
                    : new State(Rank(results), 0, sample.Value.Path);
                if (fallback.Hosts.Count > 0) settings.Set(Key, fallback);
                log.LogWarning("All {Count} Steam CDN probes failed; ranking will retry", results.Count);
                return fallback;
            }

            var ranked = new State(Rank(working), time.GetUtcNow().ToUnixTimeSeconds(), sample.Value.Path);
            settings.Set(Key, ranked);
            log.LogInformation("Steam content servers ranked: {Hosts}",
                string.Join(", ", ranked.Hosts.Select(h => $"{h.Host} {(h.BytesPerSecond ?? 0) / 1e6:F1} MB/s")));
            return ranked;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A chunk of about 1 MB from a manifest already on disk, so every server is timed with the same file.</summary>
    private (uint DepotId, string Path)? SampleInfo()
    {
        if (!Directory.Exists(manifests.Dir)) return null;
        (uint DepotId, string Path)? fallback = null;
        foreach (var file in Directory.EnumerateFiles(manifests.Dir, "*.chunks", SearchOption.AllDirectories).Take(20))
        {
            ManifestChunks m;
            try { m = ManifestStore.Read(File.ReadAllBytes(file)); }
            catch (Exception e) when (e is IOException or InvalidDataException) { continue; }
            var pick = m.Chunks.Where(c => c.Compressed is >= 256_000 and <= 1_100_000).OrderByDescending(c => c.Compressed).FirstOrDefault();
            if (pick.Sha is null) continue;
            var candidate = (m.DepotId, $"/depot/{m.DepotId}/chunk/{pick.Sha}");
            if (library is not null && library.Current.OwnerAppOf(m.DepotId, 0) > 0)
                return candidate;
            fallback ??= candidate;
        }
        return fallback;
    }
}

/// <summary>
/// Dynamic CDN host pool &amp; auth-token signer for Steam prefill jobs: rotates across ranked
/// <c>SteamCache</c> and <c>CDN</c> servers with temporary cooldowns on failure, and fetches
/// <c>GetCDNAuthToken</c> tokens on demand for third-party CDN nodes (or on 401/403).
/// </summary>
public sealed class SteamCdnPool(CdnRanking ranking, SteamAccounts accounts, TimeProvider time, ILogger<SteamCdnPool> log, SteamLibrary? library = null) : ICdnHostPool, IUrlSigner
{
    private static readonly TimeSpan ServerListTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan AuthFailCooldown = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TransientCooldown = TimeSpan.FromMinutes(2);
    private static readonly HashSet<string> EmptySet = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _hostTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _incompatibleHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _needsAuth = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(uint AppId, uint DepotId, string Host), CdnAuthToken> _tokens = new();
    private readonly SemaphoreSlim _hostsGate = new(1, 1);
    private IReadOnlyList<CdnHost> _liveHosts = [];
    private DateTimeOffset _hostsAt = DateTimeOffset.MinValue;

    public string Service => "steam";

    public string? PickHost(string gameId, string defaultHost, IReadOnlySet<string> failedHosts)
    {
        var candidates = Candidates(defaultHost).Where(h => !failedHosts.Contains(h)).ToList();
        if (candidates.Count == 0) return null;

        var now = time.GetUtcNow();
        foreach (var host in candidates)
            if (!_cooldowns.TryGetValue(host, out var until) || until <= now)
                return host;

        // Every remaining candidate is in cooldown: pick whichever cools down soonest.
        return candidates.OrderBy(h => _cooldowns.GetValueOrDefault(h, DateTimeOffset.MinValue)).First();
    }

    public void ReportFailure(string host, int? statusCode)
    {
        if (string.IsNullOrWhiteSpace(host)) return;
        var duration = statusCode is 401 or 403 or 404 ? AuthFailCooldown : TransientCooldown;
        var until = time.GetUtcNow() + duration;
        _cooldowns[host] = until;
        log.LogDebug("Steam CDN host {Host} cooled down for {Minutes:F0} min after {Status}", host, duration.TotalMinutes, statusCode?.ToString() ?? "network error");
    }

    public void ReportHostFailure(string host, int? statusCode)
    {
        if (string.IsNullOrWhiteSpace(host)) return;
        if (statusCode is 401 or 403)
        {
            var hadToken = false;
            foreach (var key in _tokens.Keys)
                if (string.Equals(key.Host, host, StringComparison.OrdinalIgnoreCase) && _tokens.TryRemove(key, out _))
                    hadToken = true;

            var isCdn = string.Equals(_hostTypes.GetValueOrDefault(host), "CDN", StringComparison.OrdinalIgnoreCase);
            if (hadToken || isCdn || !_needsAuth.TryAdd(host, 1))
                ReportFailure(host, statusCode);
            return;
        }
        ReportFailure(host, statusCode);
    }

    public async Task<IReadOnlyDictionary<string, string>> SignAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct)
    {
        var urls = await SignUrlsAsync(gameId, uris, ct);
        return urls.ToDictionary(kv => kv.Key, kv => kv.Value.PathAndQuery, StringComparer.Ordinal);
    }

    public Task<IReadOnlyDictionary<string, SignedUrl>> SignUrlsAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct) =>
        SignUrlsAsync(gameId, uris, null, null, ct);

    public async Task<IReadOnlyDictionary<string, SignedUrl>> SignUrlsAsync(
        string gameId, IReadOnlyList<string> uris, string? preferredHost, IReadOnlySet<string>? failedHosts, CancellationToken ct)
    {
        await EnsureHostsAsync(ct);
        var excluded = failedHosts ?? EmptySet;
        var host = !string.IsNullOrWhiteSpace(preferredHost)
            && !excluded.Contains(preferredHost)
            && !_incompatibleHosts.ContainsKey(preferredHost)
            ? preferredHost
            : PickHost(gameId, ranking.Best ?? "", excluded);
        var needsToken = host is not null
            && (_needsAuth.ContainsKey(host) || string.Equals(_hostTypes.GetValueOrDefault(host), "CDN", StringComparison.OrdinalIgnoreCase));

        if (!needsToken || host is null || !uint.TryParse(gameId, out var appId))
            return uris.ToDictionary(u => u, u => new SignedUrl(u, null), StringComparer.Ordinal);

        var gameSession = accounts.SessionFor(appId) ?? accounts.SessionFor();
        var tokensByDepot = new Dictionary<(uint OwnerAppId, uint DepotId), string?>();
        var result = new Dictionary<string, SignedUrl>(uris.Count, StringComparer.Ordinal);

        foreach (var uri in uris)
        {
            if (DepotOf(uri) is not { } depotId)
            {
                result[uri] = new SignedUrl(uri, null);
                continue;
            }
            var ownerAppId = library?.Current.OwnerAppOf(depotId, appId) ?? appId;
            if (!tokensByDepot.TryGetValue((ownerAppId, depotId), out var token))
            {
                var depotSession = (ownerAppId != appId ? accounts.SessionFor(ownerAppId) : null) ?? gameSession;
                token = await GetTokenAsync(depotSession, ownerAppId, depotId, host, ct);
                tokensByDepot[(ownerAppId, depotId)] = token;
            }
            result[uri] = string.IsNullOrEmpty(token)
                ? new SignedUrl(uri, null)
                : new SignedUrl(AppendToken(uri, token), host);
        }
        return result;
    }

    private async Task<string?> GetTokenAsync(ISteamSession? session, uint appId, uint depotId, string host, CancellationToken ct)
    {
        var key = (appId, depotId, host.ToLowerInvariant());
        var now = time.GetUtcNow();
        if (_tokens.TryGetValue(key, out var cached) && cached.ExpiresAt - now > TimeSpan.FromMinutes(1))
            return cached.Token;

        if (session is null) return null;
        try
        {
            var fresh = await session.CdnAuthTokenAsync(appId, depotId, host, ct);
            if (fresh is null || string.IsNullOrEmpty(fresh.Token)) return null;
            _tokens[key] = fresh;
            return fresh.Token;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogDebug(e, "Failed to get CDN auth token for app {App} depot {Depot} on {Host}", appId, depotId, host);
            return null;
        }
    }

    private async Task EnsureHostsAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_liveHosts.Count > 0 && now - _hostsAt < ServerListTtl) return;
        if (accounts.SessionFor() is not { } session) return;

        await _hostsGate.WaitAsync(ct);
        try
        {
            now = time.GetUtcNow();
            if (_liveHosts.Count > 0 && now - _hostsAt < ServerListTtl) return;
            var hosts = await session.CdnHostsAsync(ct);
            if (hosts.Count > 0)
            {
                foreach (var h in hosts)
                {
                    _hostTypes[h.Host] = h.Type;
                    if (CdnRanking.IsHttpCompatible(h)) _incompatibleHosts.TryRemove(h.Host, out _);
                    else _incompatibleHosts[h.Host] = 1;
                }
                _liveHosts = hosts.Where(CdnRanking.IsHttpCompatible).ToList();
                _hostsAt = now;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogDebug(e, "Refreshing Steam CDN host list failed");
        }
        finally
        {
            _hostsGate.Release();
        }
    }

    private List<string> Candidates(string defaultHost)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        void Add(string? h, string? type = null)
        {
            if (string.IsNullOrWhiteSpace(h) || _incompatibleHosts.ContainsKey(h)) return;
            if (type is not null) _hostTypes.TryAdd(h, type);
            if (seen.Add(h)) list.Add(h);
        }

        var ranked = ranking.Current.Hosts;
        foreach (var r in ranked.Where(r => r.BytesPerSecond is > 0)) Add(r.Host, r.Type);
        foreach (var r in ranked.Where(r => r.BytesPerSecond is null && r.Type == "SteamCache")) Add(r.Host, r.Type);
        foreach (var h in _liveHosts.Where(h => h.Type == "SteamCache")) Add(h.Host, h.Type);
        foreach (var r in ranked.Where(r => r.BytesPerSecond is null)) Add(r.Host, r.Type);
        foreach (var h in _liveHosts) Add(h.Host, h.Type);
        Add(defaultHost);
        return list;
    }

    internal static uint? DepotOf(string uri)
    {
        const string prefix = "/depot/";
        if (!uri.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = uri.AsSpan(prefix.Length);
        var slash = rest.IndexOf('/');
        return slash > 0 && uint.TryParse(rest[..slash], out var id) ? id : null;
    }

    internal static string AppendToken(string uri, string token)
    {
        if (token.StartsWith('?')) return uri + token;
        if (token.StartsWith('&')) return uri + "?" + token[1..];
        return uri.Contains('?') ? $"{uri}&{token}" : $"{uri}?{token}";
    }
}
