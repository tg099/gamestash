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
public sealed class EpicPlatform(EpicAccounts accounts, EpicApi api, Db db, CacheFiles files, EpicSdl sdl, TimeProvider time, ILogger<EpicPlatform> log) : IGamePlatform
{
    public const string Key = "epicgames";

    // the order the launcher's CDNs are tried in; all of them have the same files under the same paths
    private static readonly string[] HostOrder =
    [
        "epicgames-download1.akamaized.net", "download.epicgames.com", "download2.epicgames.com", "download3.epicgames.com",
        "download4.epicgames.com", "fastly-download.epicgames.com", "egdownload.fastly-edge.com", "cloudflare.epicgamescdn.com",
    ];

    private sealed record Owned(EpicAsset Asset, List<EpicAccount> Accounts);

    private volatile Dictionary<string, Owned> _owned = [];
    private volatile Dictionary<string, List<string>> _dlcs = [];

    public string Service => Key;

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; } = [new("User-Agent", "EpicGamesLauncher/" + EpicApi.UserAgent[(EpicApi.UserAgent.IndexOf('/') + 1)..])];

    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>Languages from the game's download definition, choosable before its manifest is read.</summary>
    public IReadOnlyList<string>? LanguagesOf(PlatformTitle title) =>
        sdl.For(title.Id) is { } defs && defs.Any(d => d.Language is not null) ? defs.Where(d => d.Language is not null).Select(d => d.Id).ToList() : null;

    public async Task<IReadOnlyList<PlatformTitle>> TitlesAsync(CancellationToken ct)
    {
        await sdl.RefreshAsync(ct);
        var linked = accounts.All();
        var owned = new Dictionary<string, Owned>(StringComparer.Ordinal);
        string? anyToken = null;
        var reached = 0;
        foreach (var a in linked.Where(a => !a.TokenInvalid))
        {
            if (await accounts.AccessAsync(a, ct) is not { } token) continue;
            anyToken ??= token;
            reached++;
            foreach (var asset in await api.AssetsAsync(token, ct))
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
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UpstreamException && !ct.IsCancellationRequested)
            {
                log.LogDebug("Epic play time of {Name} not read: {Message}", a.DisplayName, e.Message);
            }
            accounts.Synced(a.Id);
        }
        if (linked.Count > 0 && reached == 0) throw ApiException.Conflict("epic_signin");

        var items = await ItemsAsync(owned.Values.Select(o => o.Asset).ToList(), anyToken, ct);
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
        _owned = owned;
        _dlcs = dlcs;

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
    private async Task<Dictionary<string, EpicItem>> ItemsAsync(IReadOnlyList<EpicAsset> assets, string? token, CancellationToken ct)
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
                Dictionary<string, EpicItem> fetched;
                try
                {
                    fetched = await api.ItemsAsync(token, ns.Key, ns.Select(a => a.CatalogItemId).Distinct().ToList(), ct);
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UpstreamException && !ct.IsCancellationRequested)
                {
                    log.LogInformation("Epic catalog for {Namespace} not read: {Message}", ns.Key, e.Message);
                    continue;
                }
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

    private sealed record Build(string App, string Name, string Host, string BasePath, string ManifestPath, long ManifestSize, EpicManifest Manifest);

    public async Task<PlatformPlan> PlanAsync(PlatformTitle title, IReadOnlyList<string>? choices, CancellationToken ct)
    {
        if (!_owned.ContainsKey(title.Id)) await TitlesAsync(ct);
        var owned = _owned;
        if (!owned.ContainsKey(title.Id)) throw ApiException.NotFound();
        var apps = new[] { title.Id }.Concat(_dlcs.GetValueOrDefault(title.Id) ?? []).ToList();
        var names = ItemNames();
        var builds = new List<Build>();
        foreach (var app in apps)
        {
            var o = owned[app];
            string? token = null;
            foreach (var a in o.Accounts)
                if ((token = await accounts.AccessAsync(a, ct)) is not null) break;
            if (token is null) throw ApiException.Conflict("epic_signin");
            var (_, urls) = await api.ManifestUrlsAsync(token, o.Asset, ct);
            var url = urls.OrderBy(u => Array.IndexOf(HostOrder, u.Host) is var i and >= 0 ? i : HostOrder.Length).FirstOrDefault()
                      ?? throw new InvalidDataException($"no manifest for {app}");
            var pathAndQuery = url.Query.Length > 0 ? $"{url.Path}?{url.Query}" : url.Path;
            var bytes = await files.GetAsync(Key, Key, url.Host, pathAndQuery, Headers.Select(h => new KeyValuePair<string, string[]>(h.Key, [h.Value])).ToList(), 512L << 20, ct);
            var manifest = EpicManifest.Parse(bytes);
            var slash = url.Path.LastIndexOf('/');
            builds.Add(new Build(app, names.GetValueOrDefault(o.Asset.CatalogItemId) ?? app, url.Host, url.Path[..slash], pathAndQuery, bytes.LongLength, manifest));
        }

        var (options, selectedOf) = Choices(title.Id, builds.Select(b => (b.App, b.Manifest)).ToList(), choices, sdl.For(title.Id));

        var items = new List<PrefillItem>();
        var parts = new List<PlanPart>();
        foreach (var b in builds)
        {
            items.Add(new PrefillItem(b.Host, b.ManifestPath, b.ManifestSize));
            long size = 0;
            foreach (var chunk in b.Manifest.ChunksFor(selectedOf(b.App)))
            {
                items.Add(new PrefillItem(b.Host, $"{b.BasePath}/{chunk.PathIn(b.Manifest.ChunkDir)}", chunk.FileSize));
                size += chunk.FileSize;
            }
            parts.Add(new PlanPart(b.App == title.Id ? title.Name : b.Name, size));
        }
        return new PlatformPlan(title.Version, true, items, builds.Select(b => b.BasePath).Distinct().ToList(), options, parts, items.Sum(i => i.Size));
    }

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
            var preset = extras.FirstOrDefault(e => e.Language is { } l && LanguageCodes.PrimaryOf(l) == "de");
            var options = extras.Select(e => new PlanOption(e.Id, e.Name, e.Tags.Distinct().Sum(t => sizes.GetValueOrDefault(t)), e == preset)).ToList();
            var chosen = choices is null
                ? options.Where(o => o.Default).Select(o => o.Id).ToHashSet()
                : options.Where(o => choices.Any(c => c == o.Id || LanguageCodes.Same(c, o.Id))).Select(o => o.Id).ToHashSet();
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
