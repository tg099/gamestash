using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Dapper;
using Gamestash.Data;
using Gamestash.Platforms;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Web;

namespace Gamestash.Epic;

/// <summary>
/// Epic Games Store for the shared platform part: the games of all linked accounts (DLC folded into
/// their game), and per build the chunk files the Epic launcher downloads, read from the build's
/// manifest. Optional parts (install tags) can be left out per game.
/// </summary>
public sealed class EpicPlatform(EpicAccounts accounts, EpicApi api, Db db, CacheFiles files, EpicSdl sdl, TimeProvider time, ILogger<EpicPlatform> log)
    : IGamePlatform, IUrlSigner, ICdnHostPool
{
    public const string Key = "epicgames";
    private static readonly TimeSpan BadHostCooldown = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan UrlCacheTtl = TimeSpan.FromMinutes(10);

    // the order the launcher's CDNs are tried in; all of them have the same files under the same paths
    private static readonly string[] HostOrder =
    [
        "epicgames-download1.akamaized.net", "download.epicgames.com", "download2.epicgames.com", "download3.epicgames.com",
        "download4.epicgames.com", "fastly-download.epicgames.com", "egdownload.fastly-edge.com", "cloudflare.epicgamescdn.com",
    ];

    private sealed record Owned(EpicAsset Asset, List<EpicAccount> Accounts);
    private sealed record CatalogState(Dictionary<string, Owned> Owned, Dictionary<string, List<string>> Dlcs);
    private sealed record BuildUrls(string BasePath, string ManifestUri, List<EpicManifestUrl> Urls);
    private sealed record GameUrlCache(DateTimeOffset At, List<BuildUrls> Builds);

    private volatile CatalogState _catalog = new([], []);
    private readonly ConcurrentDictionary<string, GameUrlCache> _urlCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _badHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recentAuthFail = new(StringComparer.OrdinalIgnoreCase);

    public string Service => Key;

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; } = [new("User-Agent", "EpicGamesLauncher/" + EpicApi.UserAgent[(EpicApi.UserAgent.IndexOf('/') + 1)..])];

    private long Now => time.GetUtcNow().ToUnixTimeSeconds();
    private DateTimeOffset UtcNow => time.GetUtcNow();

    private async Task<T?> CallWithRefreshAsync<T>(EpicAccount a, Func<string, Task<T>> call, CancellationToken ct) where T : class
    {
        var token = await accounts.AccessAsync(a, ct);
        if (token is null) return null;
        try
        {
            return await call(token);
        }
        catch (EpicApiException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
        {
            accounts.Invalidate(a.Id, token);
            token = await accounts.AccessAsync(a, ct);
            if (token is null) return null;
            try
            {
                return await call(token);
            }
            catch (EpicApiException e2) when (e2.StatusCode == HttpStatusCode.Unauthorized)
            {
                accounts.Invalidate(a.Id, token);
                return null;
            }
        }
    }

    private async Task<(T Result, string Token)?> CallWithRefreshAndTokenAsync<T>(EpicAccount a, Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await accounts.AccessAsync(a, ct);
        if (token is null) return null;
        try
        {
            return (await call(token), token);
        }
        catch (EpicApiException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
        {
            accounts.Invalidate(a.Id, token);
            token = await accounts.AccessAsync(a, ct);
            if (token is null) return null;
            try
            {
                return (await call(token), token);
            }
            catch (EpicApiException e2) when (e2.StatusCode == HttpStatusCode.Unauthorized)
            {
                accounts.Invalidate(a.Id, token);
                return null;
            }
        }
    }

    /// <summary>Languages from the game's download definition, choosable before its manifest is read.</summary>
    public IReadOnlyList<string>? LanguagesOf(PlatformTitle title) =>
        sdl.For(title.Id) is { } defs && defs.Any(d => d.Language is not null) ? defs.Where(d => d.Language is not null).Select(d => d.Id).ToList() : null;

    public async Task<IReadOnlyList<PlatformTitle>> TitlesAsync(CancellationToken ct)
    {
        await sdl.RefreshAsync(ct);
        var linked = accounts.All();
        var owned = new Dictionary<string, Owned>(StringComparer.Ordinal);
        EpicAccount? anyAccount = null;
        string? anyToken = null;
        var reached = 0;
        Exception? lastError = null;
        foreach (var a in linked.Where(a => !a.TokenInvalid))
        {
            List<EpicAsset> assets;
            string token;
            try
            {
                var res = await CallWithRefreshAndTokenAsync(a, t => api.AssetsAsync(t, ct), ct);
                if (res is null) continue;
                (assets, token) = res.Value;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UpstreamException or JsonException or InvalidDataException && !ct.IsCancellationRequested)
            {
                log.LogInformation("Epic account {Name} not read: {Message}", a.DisplayName, e.Message);
                lastError ??= e;
                continue;
            }
            anyAccount ??= a;
            anyToken ??= token;
            reached++;
            foreach (var asset in assets)
            {
                // the Unreal Engine and its marketplace assets aren't games
                if (asset.Namespace == "ue") continue;
                if (!owned.TryGetValue(asset.AppName, out var o)) owned[asset.AppName] = o = new Owned(asset, []);
                o.Accounts.Add(a);
            }
            try
            {
                accounts.RecordPlaytime(a.Id, await api.PlaytimeAsync(token, a.AccountId, ct));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UpstreamException or JsonException && !ct.IsCancellationRequested)
            {
                log.LogDebug("Epic play time of {Name} not read: {Message}", a.DisplayName, e.Message);
            }
            accounts.Synced(a.Id);
        }
        if (linked.Count > 0 && reached == 0)
        {
            if (lastError is not null) throw lastError;
            throw ApiException.Conflict("epic_signin");
        }

        var items = await ItemsAsync(owned.Values.Select(o => o.Asset).ToList(), anyAccount, anyToken, ct);
        var byCatalog = owned.Values.GroupBy(o => o.Asset.CatalogItemId).ToDictionary(g => g.Key, g => g.First().Asset.AppName, StringComparer.Ordinal);
        var dlcs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var bases = new List<Owned>();
        foreach (var o in owned.Values)
        {
            var item = items.GetValueOrDefault(o.Asset.CatalogItemId);
            if (item?.MainGameId is { } main && byCatalog.TryGetValue(main, out var baseApp) && baseApp != o.Asset.AppName)
            {
                if (!dlcs.TryGetValue(baseApp, out var l)) dlcs[baseApp] = l = [];
                l.Add(o.Asset.AppName);
            }
            else bases.Add(o);
        }
        _catalog = new CatalogState(owned, dlcs);

        var played = accounts.LastPlayed();
        return bases.Select(o =>
        {
            var item = items.GetValueOrDefault(o.Asset.CatalogItemId);
            var extra = dlcs.GetValueOrDefault(o.Asset.AppName) ?? [];
            var version = string.Join('|', new[] { $"{o.Asset.AppName}:{o.Asset.BuildVersion}" }
                .Concat(extra.Order(StringComparer.Ordinal).Select(d => $"{d}:{owned[d].Asset.BuildVersion}")));
            var last = new[] { o.Asset.AppName }.Concat(extra).Select(x => played.TryGetValue(x, out var t) ? t : 0).Max();
            return new PlatformTitle(o.Asset.AppName, item?.Title ?? o.Asset.AppName, item?.Tall, item?.Wide, version,
                o.Accounts.Select(a => a.DisplayName).Distinct().ToList(), last > 0 ? last : null);
        }).ToList();
    }

    /// <summary>Catalog details, kept in the database and fetched again after a week.</summary>
    private async Task<Dictionary<string, EpicItem>> ItemsAsync(IReadOnlyList<EpicAsset> assets, EpicAccount? account, string? token, CancellationToken ct)
    {
        using var c = db.Open();
        var known = c.Query<(string Id, string Title, string? Tall, string? Wide, string? Main, long At)>(
                "SELECT catalog_item_id, title, image_tall, image_wide, main_game, fetched_at FROM epic_items")
            .ToDictionary(x => x.Id, x => x, StringComparer.Ordinal);
        var stale = assets.Where(a => !known.TryGetValue(a.CatalogItemId, out var k) || Now - k.At > 7 * 86400).ToList();
        if (stale.Count > 0 && token is not null)
        {
            foreach (var ns in stale.GroupBy(a => a.Namespace))
            {
                Dictionary<string, EpicItem>? fetched;
                try
                {
                    var ids = ns.Select(a => a.CatalogItemId).Distinct().ToList();
                    if (account is not null)
                        fetched = await CallWithRefreshAsync(account, t => api.ItemsAsync(t, ns.Key, ids, ct), ct);
                    else
                        fetched = await api.ItemsAsync(token, ns.Key, ids, ct);
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UpstreamException or JsonException && !ct.IsCancellationRequested)
                {
                    log.LogInformation("Epic catalog for {Namespace} not read: {Message}", ns.Key, e.Message);
                    continue;
                }
                if (fetched is null) continue;
                foreach (var miss in ns.Where(x => !fetched.ContainsKey(x.CatalogItemId)))
                    log.LogInformation("Epic catalog has no item {Id} ({App}) in {Namespace}", miss.CatalogItemId, miss.AppName, ns.Key);
                foreach (var i in fetched.Values)
                {
                    c.Execute(
                        """
                        INSERT INTO epic_items (catalog_item_id, title, image_tall, image_wide, main_game, fetched_at) VALUES (@Id, @Title, @Tall, @Wide, @MainGameId, @now)
                        ON CONFLICT (catalog_item_id) DO UPDATE SET title = excluded.title, image_tall = excluded.image_tall, image_wide = excluded.image_wide,
                            main_game = excluded.main_game, fetched_at = excluded.fetched_at
                        """,
                        new { i.Id, i.Title, i.Tall, i.Wide, i.MainGameId, now = Now });
                    known[i.Id] = (i.Id, i.Title, i.Tall, i.Wide, i.MainGameId, Now);
                }
            }
        }
        return known.Values.ToDictionary(k => k.Id, k => new EpicItem(k.Id, k.Title, k.Tall, k.Wide, k.Main), StringComparer.Ordinal);
    }

    private sealed record Build(string App, string Name, string Host, string BasePath, string ManifestPath, string Query, long ManifestSize, EpicManifest Manifest);

    private IEnumerable<EpicManifestUrl> OrderUrls(IEnumerable<EpicManifestUrl> urls, string? preferredHost = null, IReadOnlySet<string>? failedHosts = null)
    {
        var now = UtcNow;
        int Rank(string host) => Array.IndexOf(HostOrder, host) is var i and >= 0 ? i : HostOrder.Length;
        return urls
            .OrderBy(u => failedHosts is not null && failedHosts.Contains(u.Host) ? 1 : 0)
            .ThenBy(u => _badHosts.TryGetValue(u.Host, out var until) && until > now ? 1 : 0)
            .ThenBy(u => !string.IsNullOrEmpty(preferredHost) && string.Equals(u.Host, preferredHost, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(u => Rank(u.Host));
    }

    private static string BasePathOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash > 0 ? path[..slash] : "";
    }

    private async Task<List<EpicManifestUrl>> FetchAppUrlsAsync(Owned o, string app, CancellationToken ct)
    {
        foreach (var a in o.Accounts)
        {
            var res = await CallWithRefreshAsync(a, async t => (await api.ManifestUrlsAsync(t, o.Asset, ct)).Urls, ct);
            if (res is { Count: > 0 }) return res;
        }
        throw ApiException.Conflict("epic_signin");
    }

    private async Task<List<BuildUrls>> FetchGameUrlsAsync(string gameId, CancellationToken ct)
    {
        var catalog = _catalog;
        if (!catalog.Owned.ContainsKey(gameId))
        {
            await TitlesAsync(ct);
            catalog = _catalog;
        }
        if (!catalog.Owned.TryGetValue(gameId, out _)) throw ApiException.NotFound();
        var apps = new[] { gameId }.Concat(catalog.Dlcs.GetValueOrDefault(gameId) ?? []).ToList();
        var result = new List<BuildUrls>(apps.Count);
        foreach (var app in apps)
        {
            if (!catalog.Owned.TryGetValue(app, out var o)) continue;
            var urls = await FetchAppUrlsAsync(o, app, ct);
            var first = urls.FirstOrDefault() ?? throw new InvalidDataException($"no manifest for {app}");
            result.Add(new BuildUrls(BasePathOf(first.Path), first.Path, urls));
        }
        _urlCache[gameId] = new GameUrlCache(UtcNow, result);
        return result;
    }

    public async Task<PlatformPlan> PlanAsync(PlatformTitle title, IReadOnlyList<string>? choices, CancellationToken ct)
    {
        var catalog = _catalog;
        if (!catalog.Owned.ContainsKey(title.Id))
        {
            await TitlesAsync(ct);
            catalog = _catalog;
        }
        if (!catalog.Owned.ContainsKey(title.Id)) throw ApiException.NotFound();
        var apps = new[] { title.Id }.Concat(catalog.Dlcs.GetValueOrDefault(title.Id) ?? []).ToList();
        var names = ItemNames();
        var builds = new List<Build>();
        var buildUrls = new List<BuildUrls>();
        var hdrs = Headers.Select(h => new KeyValuePair<string, string[]>(h.Key, [h.Value])).ToList();
        foreach (var app in apps)
        {
            if (!catalog.Owned.TryGetValue(app, out var o)) continue;
            var urls = await FetchAppUrlsAsync(o, app, ct);
            var ordered = OrderUrls(urls).ToList();
            if (ordered.Count == 0) throw new InvalidDataException($"no manifest for {app}");

            EpicManifestUrl? used = null;
            byte[]? bytes = null;
            Exception? last = null;
            foreach (var candidate in ordered)
            {
                var pathAndQuery = candidate.Query.Length > 0 ? $"{candidate.Path}?{candidate.Query}" : candidate.Path;
                try
                {
                    bytes = await files.GetAsync(Key, Key, candidate.Host, pathAndQuery, hdrs, 512L << 20, ct);
                    used = candidate;
                    break;
                }
                catch (Exception e) when (e is CacheFileException or HttpRequestException or IOException or UpstreamException
                                          || (e is TaskCanceledException && !ct.IsCancellationRequested))
                {
                    last = e;
                    ReportFailure(candidate.Host, (e as CacheFileException)?.Status);
                    log.LogDebug("Epic manifest {App} from {Host} failed: {Message}", app, candidate.Host, e.Message);
                }
            }
            if (used is null || bytes is null) throw last!;

            var manifest = EpicManifest.Parse(bytes);
            var basePath = BasePathOf(used.Path);
            var fullPath = used.Query.Length > 0 ? $"{used.Path}?{used.Query}" : used.Path;
            buildUrls.Add(new BuildUrls(basePath, used.Path, urls));
            builds.Add(new Build(app, names.GetValueOrDefault(o.Asset.CatalogItemId) ?? app, used.Host, basePath, fullPath, used.Query, bytes.LongLength, manifest));
        }
        _urlCache[title.Id] = new GameUrlCache(UtcNow, buildUrls);

        var (options, selectedOf) = Choices(title.Id, builds.Select(b => (b.App, b.Manifest)).ToList(), choices, sdl.For(title.Id));

        var items = new List<PrefillItem>();
        var seenUris = new HashSet<string>(StringComparer.Ordinal);
        var parts = new List<PlanPart>();
        foreach (var b in builds)
        {
            var manifestUri = CacheFiles.UriOf(b.ManifestPath);
            if (seenUris.Add(manifestUri))
                items.Add(new PrefillItem(b.Host, b.ManifestPath, b.ManifestSize));
            long size = 0;
            foreach (var chunk in b.Manifest.ChunksFor(selectedOf(b.App)))
            {
                var chunkUri = $"{b.BasePath}/{chunk.PathIn(b.Manifest.ChunkDir)}";
                if (seenUris.Add(chunkUri))
                {
                    var chunkPath = b.Query.Length > 0 ? $"{chunkUri}?{b.Query}" : chunkUri;
                    items.Add(new PrefillItem(b.Host, chunkPath, chunk.FileSize));
                }
                size += chunk.FileSize;
            }
            parts.Add(new PlanPart(b.App == title.Id ? title.Name : b.Name, size));
        }
        var groups = items.Select(i => CacheGroups.Of(Key, i.Host, CacheFiles.UriOf(i.Path))).Distinct(StringComparer.Ordinal).ToList();
        return new PlatformPlan(title.Version, true, items, groups, options, parts, items.Sum(i => i.Size));
    }

    public async Task<IReadOnlyList<string>?> GroupsOfAsync(PlatformTitle title, CancellationToken ct)
    {
        var now = UtcNow;
        var builds = _urlCache.TryGetValue(title.Id, out var cached) && now - cached.At < UrlCacheTtl
            ? cached.Builds
            : await FetchGameUrlsAsync(title.Id, ct);
        return builds.Select(b => b.BasePath).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyDictionary<string, string>> SignAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct) =>
        (await SignUrlsAsync(gameId, uris, ct)).ToDictionary(kv => kv.Key, kv => kv.Value.PathAndQuery, StringComparer.Ordinal);

    public Task<IReadOnlyDictionary<string, SignedUrl>> SignUrlsAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct) =>
        SignUrlsAsync(gameId, uris, null, null, ct);

    public async Task<IReadOnlyDictionary<string, SignedUrl>> SignUrlsAsync(
        string gameId, IReadOnlyList<string> uris, string? preferredHost, IReadOnlySet<string>? failedHosts, CancellationToken ct)
    {
        if (uris.Count == 0) return new Dictionary<string, SignedUrl>();
        var now = UtcNow;
        var builds = _urlCache.TryGetValue(gameId, out var cached) && now - cached.At < UrlCacheTtl
            ? cached.Builds
            : await FetchGameUrlsAsync(gameId, ct);

        var result = new Dictionary<string, SignedUrl>(uris.Count, StringComparer.Ordinal);
        foreach (var uri in uris)
        {
            var matched = builds
                .Where(b => b.BasePath.Length > 0 && uri.StartsWith(b.BasePath + "/", StringComparison.Ordinal))
                .OrderByDescending(b => b.BasePath.Length)
                .FirstOrDefault()
                ?? builds.FirstOrDefault(b => string.Equals(b.ManifestUri, uri, StringComparison.Ordinal))
                ?? builds.FirstOrDefault();
            if (matched is null) continue;
            var best = OrderUrls(matched.Urls, preferredHost, failedHosts).FirstOrDefault();
            if (best is null) continue;
            var pathAndQuery = best.Query.Length > 0 ? $"{uri}?{best.Query}" : uri;
            result[uri] = new SignedUrl(pathAndQuery, best.Host);
        }
        return result;
    }

    public void ReportHostFailure(string host, int? statusCode)
    {
        if (string.IsNullOrWhiteSpace(host)) return;
        var h = host.ToLowerInvariant();
        var now = UtcNow;
        if (statusCode is 401 or 403)
        {
            // Token may have expired: drop cached manifest URLs so the next SignUrlsAsync fetches fresh queryParams.
            _urlCache.Clear();
            // If the same host fails 401/403 repeatedly, temporarily fail over to another CDN mirror too.
            if (_recentAuthFail.TryGetValue(h, out var prev) && now - prev < TimeSpan.FromSeconds(30))
                _badHosts[h] = now + BadHostCooldown;
            _recentAuthFail[h] = now;
            return;
        }
        if (statusCode is null or 404 or 408 or 429 or >= 500)
            _badHosts[h] = now + BadHostCooldown;
    }

    public string? PickHost(string gameId, string defaultHost, IReadOnlySet<string> failedHosts)
    {
        var now = UtcNow;
        var fromGame = _urlCache.TryGetValue(gameId, out var cached)
            ? cached.Builds.SelectMany(b => b.Urls).Select(u => u.Host).ToList()
            : [];
        var candidates = (fromGame.Count > 0 ? fromGame.Concat([defaultHost]) : new[] { defaultHost }.Concat(HostOrder))
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(h => !failedHosts.Contains(h))
            .ToList();
        if (candidates.Count == 0) return null;
        return candidates.FirstOrDefault(h => !_badHosts.TryGetValue(h, out var until) || until <= now)
            ?? candidates.OrderBy(h => _badHosts.TryGetValue(h, out var until) ? until : DateTimeOffset.MinValue).First();
    }

    public void ReportFailure(string host, int? statusCode) => ReportHostFailure(host, statusCode);

    /// <summary>
    /// What can be chosen and which install tags that means per build. With a download definition: its
    /// languages (German by default) and optional content (off by default), for the game and its DLC
    /// (they use the same tags); the required tags, files without a tag and tags the definition doesn't
    /// mention always load.
    /// Without one: the install tags themselves, all chosen by default; chosen ids that aren't tags of
    /// the game (a default language) don't count.
    /// </summary>
    internal static (List<PlanOption> Options, Func<string, IReadOnlySet<string>?> SelectedOf) Choices(
        string mainApp, IReadOnlyList<(string App, EpicManifest Manifest)> builds, IReadOnlyList<string>? choices, IReadOnlyList<SdlEntry>? defs)
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (_, m) in builds)
            foreach (var (tag, size) in m.TagSizes())
                sizes[tag] = sizes.GetValueOrDefault(tag) + size;
        if (defs is { Count: > 0 })
        {
            var extras = defs.Where(d => d.Key != EpicSdl.Required && d.Tags.Any(sizes.ContainsKey)).ToList();
            var preset = extras.FirstOrDefault(e => e.Language is { } l && LanguageCodes.PrimaryOf(l) == "de")
                         ?? extras.FirstOrDefault(e => e.Language is { } l && LanguageCodes.PrimaryOf(l) == "en")
                         ?? extras.FirstOrDefault(e => e.Language is not null);
            var options = extras.Select(e => new PlanOption(e.Id, e.Name, e.Tags.Distinct().Sum(t => sizes.GetValueOrDefault(t)), e == preset)).ToList();
            HashSet<string> chosen;
            if (choices is null)
                chosen = options.Where(o => o.Default).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
            else if (choices.Count == 0)
                chosen = new HashSet<string>(StringComparer.Ordinal);
            else
            {
                var matched = extras.Where(e => choices.Any(c => c == e.Id || (e.Language is not null && LanguageCodes.Same(c, e.Id))))
                    .Select(e => e.Id)
                    .ToHashSet(StringComparer.Ordinal);
                chosen = matched.Count > 0 ? matched : options.Where(o => o.Default).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
            }
            var mentioned = defs.SelectMany(d => d.Tags).ToHashSet(StringComparer.Ordinal);
            var tags = new HashSet<string>(StringComparer.Ordinal) { "" };
            tags.UnionWith(defs.Where(d => d.Key == EpicSdl.Required).SelectMany(d => d.Tags));
            tags.UnionWith(extras.Where(e => chosen.Contains(e.Id)).SelectMany(e => e.Tags));
            tags.UnionWith(sizes.Keys.Where(t => !mentioned.Contains(t)));
            return (options, _ => tags);
        }

        var tagSizes = sizes;
        var plain = tagSizes.OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase).Select(t => new PlanOption(t.Key, t.Key, t.Value, true)).ToList();
        var picked = choices?.Where(tagSizes.ContainsKey).ToHashSet(StringComparer.Ordinal);
        // nothing chosen that the game has (only default languages, say): everything, as without a choice
        IReadOnlySet<string>? selected = picked is { Count: > 0 } || choices is { Count: 0 } ? picked : null;
        return (plain, _ => selected);
    }

    private Dictionary<string, string> ItemNames()
    {
        using var c = db.Open();
        return c.Query<(string, string)>("SELECT catalog_item_id, title FROM epic_items").ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
    }
}
