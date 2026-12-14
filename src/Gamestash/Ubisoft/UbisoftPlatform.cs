using System.Collections.Concurrent;
using Gamestash.Platforms;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Web;

namespace Gamestash.Ubisoft;

/// <summary>
/// Ubisoft Connect for the shared platform part: the games of all linked accounts, and per version the
/// slices a fresh install downloads, read from the game's manifest. Everything about a game goes through
/// Demux (ownership_service for the library and a download token, download_service for addresses); the
/// files themselves come over plain HTTP from Ubisoft's CDN under signed addresses, which the prefill
/// engine asks for right before downloading (<see cref="IUrlSigner"/>).
/// </summary>
public sealed class UbisoftPlatform(UbisoftAccounts accounts, CacheFiles files, ILogger<UbisoftPlatform> log) : IGamePlatform, IUrlSigner, IAsyncDisposable
{
    public const string Key = "uplay";
    private const string Downloads = "/uplaypc/downloads/";

    // OwnedGame.product_type: Game, PreOrderGame; state: Downloadable, Playable
    private static readonly HashSet<ulong> GameTypes = [0, 2];
    private static readonly HashSet<ulong> InstallableStates = [2, 3];

    /// <summary>A game in the library: its manifest, who has it, and every product those accounts own (for DLC chunks).</summary>
    /// <param name="OwnedBy">per account, every product it owns (for DLC chunks)</param>
    private sealed record Owned(uint ProductId, string Manifest, List<UbisoftAccount> Accounts, Dictionary<long, HashSet<uint>> OwnedBy);

    private const int SignBatchSize = 40;
    private static readonly TimeSpan BadHostCooldown = TimeSpan.FromMinutes(2);

    private volatile Dictionary<string, Owned> _owned = [];
    private readonly ConcurrentDictionary<uint, (DateTimeOffset At, UbisoftConfig Config)> _configs = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _badHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _sign = new(1, 1);
    private Signing? _signing;

    /// <summary>An open download_service connection for one game, reused while its token holds.</summary>
    private sealed record Signing(uint ProductId, long AccountId, string Ticket, Demux Demux, DemuxConnection Download, DateTimeOffset Expires);

    public string Service => Key;

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; } = [];

    // the game's own list replaces these once its manifest is read
    public IReadOnlyList<string>? LanguagesOf(PlatformTitle title) => LanguageCodes.Common;

    public async Task<IReadOnlyList<PlatformTitle>> TitlesAsync(CancellationToken ct)
    {
        var linked = accounts.All();
        var owned = new Dictionary<string, Owned>(StringComparer.Ordinal);
        var reached = 0;
        foreach (var a in linked.Where(a => !a.TokenInvalid))
        {
            if (await accounts.SessionAsync(a, ct) is not { } s) continue;
            Demux? demux = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    demux = await Demux.ConnectAsync(s.Ticket, log, ct);
                    break;
                }
                catch (UbiApiException e) when (e.StatusCode is System.Net.HttpStatusCode.Unauthorized)
                {
                    accounts.Invalidate(a.Id, s.Ticket);
                    if (attempt == 0 && await accounts.SessionAsync(a, ct) is { } fresh)
                    {
                        s = fresh;
                        continue;
                    }
                    // this account's ticket is refused (or it is banned): the others are still read
                    log.LogInformation("Ubisoft account {Name}: {Message}", a.DisplayName, e.Message);
                    demux = null;
                    break;
                }
                catch (Exception e) when (IsNetwork(e) && !ct.IsCancellationRequested)
                {
                    throw new HttpRequestException($"Ubisoft not reached: {e.Message}", e);
                }
            }
            if (demux is null) continue;
            await using var _ = demux;
            List<ProtoMessage> games;
            DemuxConnection ownership;
            try
            {
                ownership = await demux.OpenAsync("ownership_service", ct);
                games = await OwnedGamesAsync(ownership, s, ct);
            }
            catch (Exception e) when (IsNetwork(e) && !ct.IsCancellationRequested)
            {
                throw new HttpRequestException($"Ubisoft not reached: {e.Message}", e);
            }
            reached++;
            // DLC chunks name their products by product or Uplay id: both count
            var all = games.Select(g => (uint)g.UInt(1)).Concat(games.Select(g => (uint)g.UInt(19))).Where(x => x != 0).ToHashSet();
            foreach (var g in games)
            {
                var id = (uint)g.UInt(1);
                var manifest = g.String(21);
                if (string.IsNullOrWhiteSpace(manifest) || !GameTypes.Contains(g.UInt(8)) || !InstallableStates.Contains(g.UInt(13))) continue;
                if (g.Bool(37) || !g.Bool(20) && g.UInt(13) != 3) continue;
                if (!_configs.TryGetValue(id, out var cfg) || DateTimeOffset.UtcNow - cfg.At > TimeSpan.FromDays(1))
                {
                    var text = g.String(17);
                    if (string.IsNullOrWhiteSpace(text)) text = await ConfigAsync(ownership, s, id, ct);
                    _configs[id] = cfg = (DateTimeOffset.UtcNow, UbisoftConfig.Parse(text));
                }
                var key = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!owned.TryGetValue(key, out var o)) owned[key] = o = new Owned(id, manifest.Trim(), [], []);
                o.Accounts.Add(a);
                o.OwnedBy[a.Id] = all;
            }
            accounts.Synced(a.Id);
        }
        if (linked.Count > 0 && reached == 0) throw ApiException.Conflict("ubisoft_signin");
        _owned = owned;
        return owned.Values.Select(o =>
        {
            var c = _configs.TryGetValue(o.ProductId, out var x) ? x.Config : new UbisoftConfig(null, null, null);
            return new PlatformTitle(o.ProductId.ToString(System.Globalization.CultureInfo.InvariantCulture), c.Name ?? $"Ubisoft {o.ProductId}",
                c.Thumb, c.Background, o.Manifest, o.Accounts.Select(a => a.DisplayName).Distinct().ToList(), null);
        }).ToList();
    }

    /// <summary>Demux not reached or gone mid-way; to the rest of Gamestash that is the platform being unreachable.</summary>
    private static bool IsNetwork(Exception e) =>
        e is IOException or TimeoutException or ObjectDisposedException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException;

    /// <summary>ownership_service Initialize: every product the account has.</summary>
    private static async Task<List<ProtoMessage>> OwnedGamesAsync(DemuxConnection ownership, UbiSession s, CancellationToken ct)
    {
        var rsp = await ownership.RequestAsync(r => r
            .Message(2, new ProtoWriter().Bool(2, true).UInt(3, 7).Bool(5, false))
            .String(30, s.Ticket).String(31, s.SessionId), ct, TimeSpan.FromMinutes(2));
        var init = rsp.Message(2) ?? throw new InvalidDataException("Ubisoft sent no library");
        if (!init.Bool(1)) throw new InvalidDataException("Ubisoft refused the library");
        return init.Message(2)?.Messages(1).ToList() ?? [];
    }

    private async Task<string?> ConfigAsync(DemuxConnection ownership, UbiSession s, uint productId, CancellationToken ct)
    {
        try
        {
            var rsp = await ownership.RequestAsync(r => r.Message(9, new ProtoWriter().UInt(1, productId)).String(30, s.Ticket).String(31, s.SessionId), ct);
            var cfg = rsp.Message(9);
            return cfg?.UInt(1) == 1 ? cfg.Value.String(3) : null;
        }
        catch (Exception e) when (e is TimeoutException or IOException or InvalidDataException)
        {
            log.LogDebug("Ubisoft configuration of {Product} not read: {Message}", productId, e.Message);
            return null;
        }
    }

    // ------------------------------------------------------------------ plans
    public async Task<PlatformPlan> PlanAsync(PlatformTitle title, IReadOnlyList<string>? choices, CancellationToken ct)
    {
        if (!_owned.ContainsKey(title.Id)) await TitlesAsync(ct);
        if (!_owned.TryGetValue(title.Id, out var o)) throw ApiException.NotFound();
        var url = (await SignAsync(o, [$"manifests/{o.Manifest}.manifest"], ct)).Values.FirstOrDefault()
                  ?? throw new InvalidDataException($"Ubisoft gave no address for the manifest of {title.Id}");
        var u = new Uri(url);
        var bytes = await files.GetAsync(Key, Key, u.Host.ToLowerInvariant(), u.PathAndQuery, [], 512L << 20, ct);
        var manifest = UbisoftManifest.Parse(bytes);
        // the DLC of the account whose token signs the downloads: Ubisoft signs only what that account owns
        var (signer, _) = await SignerAsync(o, ct);
        var plan = Plan(title, manifest, u.Host.ToLowerInvariant(), u.AbsolutePath, o.OwnedBy[signer.Id], choices);
        return plan with { Items = [new PrefillItem(u.Host.ToLowerInvariant(), u.AbsolutePath, bytes.LongLength), .. plan.Items] };
    }

    /// <summary>
    /// The slices of the chunks a PC installs: those without a language, those of the chosen languages,
    /// optional content if chosen, and DLC content only where the account owns the DLC.
    /// </summary>
    internal static PlatformPlan Plan(PlatformTitle title, UbisoftManifest manifest, string host, string manifestPath, IReadOnlySet<uint> owned, IReadOnlyList<string>? choices)
    {
        const string Optional = "optional";
        var at = manifestPath.IndexOf("/manifests/", StringComparison.Ordinal);
        var basePath = at > 0 ? manifestPath[..at] : $"/uplaypc/downloads/{title.Id}";
        var languages = manifest.Languages.Concat(manifest.Chunks.Select(c => c.Language)).Where(l => l.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        var defaults = languages.Where(l => l.StartsWith("de", StringComparison.OrdinalIgnoreCase)).Take(1).ToList();
        if (defaults.Count == 0) defaults = languages.Where(l => l.StartsWith("en", StringComparison.OrdinalIgnoreCase)).Take(1).ToList();
        if (defaults.Count == 0) defaults = languages.Take(1).ToList();
        // chosen languages in the manifest's spelling, plus "optional" if it is chosen
        var chosen = LanguageCodes.Pick(choices ?? defaults, languages).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if ((choices ?? []).Contains(Optional)) chosen.Add(Optional);
        if (!chosen.Overlaps(languages) && languages.Count > 0) chosen.UnionWith(defaults);

        bool Owned(UbiChunk c) => c.UplayIds.Count == 0 || c.UplayIds.Any(owned.Contains);
        var items = new Dictionary<string, PrefillItem>(StringComparer.Ordinal);
        long Size(IEnumerable<UbiChunk> chunks) =>
            chunks.SelectMany(c => c.Files).SelectMany(f => f.Slices).DistinctBy(s => Convert.ToHexString(s.Sha1)).Sum(s => (long)s.DownloadSize);

        foreach (var c in manifest.Chunks)
        {
            if (!Owned(c)) continue;
            if (c.Language.Length > 0 && !chosen.Contains(c.Language)) continue;
            if (c.Optional && c.Language.Length == 0 && !chosen.Contains(Optional)) continue;
            foreach (var f in c.Files)
                foreach (var s in f.Slices)
                {
                    var path = $"{basePath}/{manifest.SlicePath(s.Sha1)}";
                    items.TryAdd(path, new PrefillItem(host, path, s.DownloadSize));
                }
        }

        var options = languages.Select(l => new PlanOption(l, l, Size(manifest.Chunks.Where(c => Owned(c) && c.Language.Equals(l, StringComparison.OrdinalIgnoreCase))),
            defaults.Contains(l))).ToList();
        var optionalSize = Size(manifest.Chunks.Where(c => Owned(c) && c.Optional && c.Language.Length == 0));
        if (optionalSize > 0) options.Add(new PlanOption(Optional, Optional, optionalSize, false));
        var size = items.Values.Sum(i => i.Size);
        var groups = items.Values.Select(i => CacheGroups.Of(Key, host, i.Path)).Append(CacheGroups.Of(Key, host, manifestPath)).Distinct().ToList();
        return new PlatformPlan(title.Version, true, [.. items.Values], groups, options, [new PlanPart(title.Name, size)], size);
    }

    // ------------------------------------------------------------------ signed addresses
    public async Task<IReadOnlyDictionary<string, string>> SignAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct) =>
        (await SignUrlsAsync(gameId, uris, ct)).ToDictionary(kv => kv.Key, kv => kv.Value.PathAndQuery, StringComparer.Ordinal);

    public async Task<IReadOnlyDictionary<string, SignedUrl>> SignUrlsAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct)
    {
        if (uris.Count == 0) return new Dictionary<string, SignedUrl>();
        if (!_owned.ContainsKey(gameId)) await TitlesAsync(ct);
        if (!_owned.TryGetValue(gameId, out var o)) throw new IOException($"Ubisoft game {gameId} isn't in any linked library");
        var relative = MapRelativeUris(o.ProductId, uris);
        var signed = await SignAsync(o, [.. relative.Keys], ct);
        return ToSignedUrls(relative, signed, log);
    }

    internal static Dictionary<string, string> MapRelativeUris(uint productId, IEnumerable<string> uris)
    {
        var marker = $"/{productId}/";
        var relative = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var uri in uris)
        {
            // below the game's download folder, whatever it is called (the plan takes it from the manifest's address)
            if (uri.StartsWith(Downloads, StringComparison.Ordinal) && uri.IndexOf('/', Downloads.Length) is var end && end > Downloads.Length)
                relative[uri[(end + 1)..]] = uri;
            else if (uri.IndexOf(marker, StringComparison.Ordinal) is var i and >= 0)
                relative[uri[(i + marker.Length)..]] = uri;
        }
        return relative;
    }

    internal static Dictionary<string, SignedUrl> ToSignedUrls(IReadOnlyDictionary<string, string> relative, IReadOnlyDictionary<string, string> signed, ILogger? log = null)
    {
        var result = new Dictionary<string, SignedUrl>(StringComparer.Ordinal);
        foreach (var (rel, url) in signed)
            if (relative.TryGetValue(rel, out var uri) && Uri.TryCreate(url, UriKind.Absolute, out var u))
            {
                if (u.AbsolutePath != uri) log?.LogDebug("Ubisoft signed {Uri} as {Path}", uri, u.AbsolutePath);
                result[uri] = new SignedUrl(u.PathAndQuery, u.Host.ToLowerInvariant());
            }
        return result;
    }

    public void ReportHostFailure(string host, int? statusCode)
    {
        if (string.IsNullOrWhiteSpace(host)) return;
        // 404 may be file-specific; deprioritize on connection/server/auth errors
        if (statusCode is null or 401 or 403 or 408 or 429 or >= 500)
            _badHosts[host.ToLowerInvariant()] = DateTimeOffset.UtcNow + BadHostCooldown;
    }

    internal static string? PickBestUrl(IEnumerable<string> candidates, Func<string, bool> isBadHost)
    {
        string? best = null;
        var bestScore = int.MaxValue;
        foreach (var raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var u)) continue;
            var bad = isBadHost(u.Host) ? 2 : 0;
            var https = u.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            var score = bad + https;
            if (score < bestScore)
            {
                bestScore = score;
                best = raw;
                if (score == 0) break;
            }
        }
        return best ?? candidates.FirstOrDefault(x => !string.IsNullOrEmpty(x));
    }

    /// <summary>download_service addresses for paths below a game's folder ("slices_v3/d/4D6E…"), by path.</summary>
    private async Task<Dictionary<string, string>> SignAsync(Owned o, IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0) return new Dictionary<string, string>(StringComparer.Ordinal);
        await _sign.WaitAsync(ct);
        try
        {
            return await SignChunkedAsync(paths, async chunk =>
            {
                var s = await SigningAsync(o, ct);
                var rsp = await s.Download.RequestAsync(r =>
                {
                    var req = new ProtoWriter().UInt(1, o.ProductId);
                    foreach (var p in chunk) req.String(2, p);
                    return r.Message(3, new ProtoWriter().Message(1, req));
                }, ct);
                var answer = rsp.Message(3)?.Messages(1).FirstOrDefault() ?? throw new InvalidDataException("Ubisoft sent no addresses");
                if (answer.UInt(1) != 0) throw new UbiApiException("Ubisoft says the game isn't owned", System.Net.HttpStatusCode.Forbidden, null);
                var now = DateTimeOffset.UtcNow;
                bool IsBad(string h) => _badHosts.TryGetValue(h, out var until) && until > now;
                return answer.Messages(2).Select(d => PickBestUrl(d.Strings(1), IsBad)).ToList();
            }, async e =>
            {
                if (e is UbiApiException { StatusCode: System.Net.HttpStatusCode.Unauthorized } && _signing is { } cur)
                    accounts.Invalidate(cur.AccountId, cur.Ticket);
                await DropSigningAsync();
            }, ct);
        }
        finally
        {
            _sign.Release();
        }
    }

    internal static async Task<Dictionary<string, string>> SignChunkedAsync(
        IReadOnlyList<string> paths,
        Func<string[], Task<List<string?>>> fetchChunk,
        Func<Exception, Task> onDrop,
        CancellationToken ct)
    {
        var result = new Dictionary<string, string>(paths.Count, StringComparer.Ordinal);
        foreach (var chunk in paths.Chunk(SignBatchSize))
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var urls = await fetchChunk(chunk);
                    for (var i = 0; i < Math.Min(chunk.Length, urls.Count); i++)
                        if (!string.IsNullOrEmpty(urls[i])) result[chunk[i]] = urls[i]!;
                    break;
                }
                catch (Exception e) when (attempt == 0 && (IsNetwork(e) || e is UbiApiException or InvalidDataException) && !ct.IsCancellationRequested)
                {
                    await onDrop(e);
                }
                catch (Exception e) when (e is UbiApiException or InvalidDataException)
                {
                    await onDrop(e);
                    throw;
                }
                catch (Exception e) when (IsNetwork(e) && !ct.IsCancellationRequested)
                {
                    await onDrop(e);
                    throw new HttpRequestException($"Ubisoft's download service not reached: {e.Message}", e);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// The account that signs a game's downloads (and whose DLC the plan has): of those that have the game
    /// and are signed in, the one that owns the most of it.
    /// </summary>
    private async Task<(UbisoftAccount Account, UbiSession Session)> SignerAsync(Owned o, CancellationToken ct)
    {
        foreach (var a in o.Accounts.OrderByDescending(a => o.OwnedBy.TryGetValue(a.Id, out var set) ? set.Count : 0).ThenBy(a => a.Id))
            if (await accounts.SessionAsync(a, ct) is { } session) return (a, session);
        throw ApiException.Conflict("ubisoft_signin");
    }

    /// <summary>A download_service connection initialised with an ownership token for the game.</summary>
    private async Task<Signing> SigningAsync(Owned o, CancellationToken ct)
    {
        if (_signing is { } cur && cur.ProductId == o.ProductId && cur.Demux.Alive && cur.Expires - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(2)) return cur;
        await DropSigningAsync();
        var (account, session) = await SignerAsync(o, ct);
        for (var attempt = 0; ; attempt++)
        {
            Demux demux;
            try
            {
                demux = await Demux.ConnectAsync(session.Ticket, log, ct);
            }
            catch (UbiApiException e) when (attempt == 0 && e.StatusCode is System.Net.HttpStatusCode.Unauthorized)
            {
                accounts.Invalidate(account.Id, session.Ticket);
                (account, session) = await SignerAsync(o, ct);
                continue;
            }
            try
            {
                var ownership = await demux.OpenAsync("ownership_service", ct);
                await OwnedGamesAsync(ownership, session, ct);
                var rsp = await ownership.RequestAsync(r => r.Message(28, new ProtoWriter().UInt(1, o.ProductId)).String(30, session.Ticket).String(31, session.SessionId), ct);
                var token = rsp.Message(27) ?? throw new InvalidDataException("Ubisoft sent no download token");
                if (!token.Bool(1) || token.String(2) is not { Length: > 0 } t) throw new UbiApiException("Ubisoft refused a download token", System.Net.HttpStatusCode.Forbidden, null);
                var expires = token.UInt(3) is > 0 and var exp ? DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(exp, 253402300799)) : DateTimeOffset.UtcNow.AddMinutes(30);
                var download = await demux.OpenAsync("download_service", ct);
                var init = await download.RequestAsync(r => r.Message(2, new ProtoWriter().String(5, t).String(6, "")), ct);
                if (init.Message(2)?.Bool(1) != true) throw new UbiApiException("Ubisoft's download service refused the token", System.Net.HttpStatusCode.Forbidden, null);
                return _signing = new Signing(o.ProductId, account.Id, session.Ticket, demux, download, expires);
            }
            catch
            {
                await demux.DisposeAsync();
                throw;
            }
        }
    }

    private async Task DropSigningAsync()
    {
        if (_signing is { } s)
        {
            _signing = null;
            await s.Demux.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync() => await DropSigningAsync();
}
