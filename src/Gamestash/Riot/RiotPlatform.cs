using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gamestash.Data;
using Gamestash.Platforms;
using Gamestash.Prefill;
using Gamestash.Proxy;

namespace Gamestash.Riot;

/// <summary>A Riot game Gamestash knows: its product id in Riot's client configuration.</summary>
public sealed record RiotProduct(string Id, string Name);

/// <summary>
/// Riot's games for the shared platform part. No account is needed: Riot's client configuration, release
/// lists and CDN are open, and every game is listed. Each game is one or more artifacts (League: its
/// client and the game), each a release manifest that is either named in the configuration or the
/// newest release of a version set. A manifest lists bundles on the product's host
/// (lol.dyn.riotcdn.net, valorant.dyn.riotcdn.net …); a PC fetches the chunks it needs from them with
/// range requests, so Gamestash loads the 1 MiB slices of the bundles those chunks lie in.
/// </summary>
public sealed partial class RiotPlatform(CacheFiles files, IHttpClientFactory http, PlatformStore store, ILogger<RiotPlatform> log,
    Settings? settings = null, IConfiguration? env = null) : IGamePlatform
{
    public const string Key = "riot";
    public const string League = "league_of_legends";
    private const string RegionKey = "riot.region";
    private const string CountryKey = "riot.country";
    private const string DefaultRegion = "EUW";
    /// <summary>Where the PCs are, for tags Riot gives by country (Valorant's "mature").</summary>
    private const string DefaultCountry = "DEU";
    private const string BundlePath = "/channels/public/bundles/";

    internal string Region => ValidCode(settings?.Get<string>(RegionKey)) ?? ValidCode(env?["GAMESTASH_RIOT_REGION"]) ?? DefaultRegion;
    internal string Country => ValidCode(settings?.Get<string>(CountryKey)) ?? ValidCode(env?["GAMESTASH_RIOT_COUNTRY"]) ?? DefaultCountry;

    private static string? ValidCode(string? value)
    {
        var s = value?.Trim();
        return !string.IsNullOrEmpty(s) && s.Length <= 16 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? s : null;
    }

    public static readonly RiotProduct[] Known =
    [
        new(League, "League of Legends"),
        new("valorant", "VALORANT"),
        new("teamfighttactics", "Teamfight Tactics"),
        new("lion", "2XKO"),
        new("bacon", "Legends of Runeterra"),
    ];

    /// <summary>Tags a Windows PC always has; manifests list them next to the languages.</summary>
    private static readonly string[] AlwaysTags = ["windows"];

    private readonly ConcurrentDictionary<string, (DateTimeOffset At, Release Info)> _releases = new();
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, string? Card)> _art = new();

    [GeneratedRegex("^[a-z]{2}_[A-Z]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex Locale();

    /// <summary>One manifest of a game as its configuration names it.</summary>
    /// <param name="Manifest">the manifest's URL; null while it still has to be asked for (<paramref name="Sieve"/>)</param>
    /// <param name="Tags">the tags a PC here installs with (besides the languages)</param>
    internal sealed record ArtifactRef(string Id, string? Manifest, string? Sieve, IReadOnlyList<string> Tags);

    internal sealed record ProductConfig(string Name, string? Theme, IReadOnlyList<ArtifactRef> Artifacts, IReadOnlyList<string>? Locales = null);

    /// <summary>A manifest that is current right now.</summary>
    internal sealed record Artifact(string Id, string Manifest, string? Version, IReadOnlyList<string> Tags)
    {
        public string Host => HostOf(Manifest);
    }

    /// <summary>What a PC installs of a game right now.</summary>
    internal sealed record Release(string Product, string Name, string? Theme, IReadOnlyList<Artifact> Artifacts, IReadOnlyList<string>? Locales = null)
    {
        // numbered releases first ("16.23.8418428 · C6D6240C704B9A8F"): that's the part people know
        public string Version => string.Join(" · ", Artifacts.OrderBy(a => a.Version is null).Select(a => a.Version ?? IdOf(a.Manifest)));
    }

    public string Service => Key;

    // all of a host's bundles lie in one folder, shared between versions
    public bool SharedGroups => true;

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; } = [new("User-Agent", "RiotNetwork/1.0.0")];

    public async Task<IReadOnlyList<PlatformTitle>> TitlesAsync(CancellationToken ct)
    {
        var titles = new List<PlatformTitle>();
        Exception? failed = null;
        foreach (var p in Known)
        {
            try
            {
                var r = await ReleaseAsync(p.Id, fresh: true, ct);
                titles.Add(new PlatformTitle(p.Id, r.Name, null, await CardAsync(r, ct), r.Version, [], null));
            }
            catch (Exception e) when (e is HttpRequestException or InvalidDataException or JsonException or TaskCanceledException or UpstreamException && !ct.IsCancellationRequested)
            {
                log.LogInformation("Riot {Product}: release not read: {Message}", p.Id, e.Message);
                failed ??= e;
                // one game Riot doesn't answer for doesn't hold up the others: it stays as it was
                if (store.Game(Key, p.Id) is { Version: { Length: > 0 } last } g) titles.Add(new PlatformTitle(p.Id, g.Name, g.Image, g.ImageWide, last, [], null));
            }
        }
        if (failed is not null && titles.Count == 0) throw failed;
        return titles;
    }

    private async Task<Release> ReleaseAsync(string product, bool fresh, CancellationToken ct)
    {
        if (!fresh && _releases.TryGetValue(product, out var known) && DateTimeOffset.UtcNow - known.At < TimeSpan.FromMinutes(10)) return known.Info;
        var client = http.CreateClient(PlatformHttp.Name);
        using var cfg = JsonDocument.Parse(await client.GetStringAsync(
            $"https://clientconfig.rpg.riotgames.com/api/v1/config/public?namespace=keystone.products.{Uri.EscapeDataString(product)}.patchlines", ct));
        var config = ReadProduct(cfg.RootElement, product, Region, Country);
        var artifacts = new List<Artifact>();
        foreach (var a in config.Artifacts)
        {
            if (a.Manifest is not null)
            {
                artifacts.Add(new Artifact(a.Id, a.Manifest, null, a.Tags));
                continue;
            }
            using var sieve = JsonDocument.Parse(await client.GetStringAsync(a.Sieve!, ct));
            var (manifest, version) = NewestRelease(sieve.RootElement);
            artifacts.Add(new Artifact(a.Id, manifest, version, a.Tags));
        }
        var name = Known.FirstOrDefault(k => k.Id == product)?.Name ?? config.Name;
        var info = new Release(product, name, config.Theme, artifacts, config.Locales);
        _releases[product] = (DateTimeOffset.UtcNow, info);
        return info;
    }

    /// <summary>The picture Riot's own client shows for the game in its library, from the game's theme; asked for once a day.</summary>
    private async Task<string?> CardAsync(Release r, CancellationToken ct)
    {
        if (_art.TryGetValue(r.Product, out var known) && DateTimeOffset.UtcNow - known.At < TimeSpan.FromDays(1)) return known.Card;
        string? card = known.Card;
        if (r.Theme is { } theme && Uri.TryCreate(theme, UriKind.Absolute, out var themeUri))
        {
            try
            {
                using var doc = JsonDocument.Parse(await http.CreateClient(PlatformHttp.Name).GetStringAsync(themeUri, ct));
                card = CardOf(doc.RootElement, themeUri) ?? card;
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or UpstreamException && !ct.IsCancellationRequested)
            {
                log.LogDebug("Riot theme of {Product} not read: {Message}", r.Product, e.Message);
            }
        }
        _art[r.Product] = (DateTimeOffset.UtcNow, card);
        return card;
    }

    /// <summary>The library card of a theme manifest, as an absolute HTTPS URL.</summary>
    internal static string? CardOf(JsonElement theme, Uri themeUri)
    {
        if (theme.ValueKind != JsonValueKind.Object) return null;
        var rel = theme.TryGetProperty("game_library", out var gl) && gl.ValueKind == JsonValueKind.Object
            ? Str(gl, "game_card_image") ?? Str(gl, "product_card_image")
            : null;
        rel ??= theme.TryGetProperty("product_details", out var pd) && pd.ValueKind == JsonValueKind.Object
            ? Str(pd, "background_image")
            : null;
        if (string.IsNullOrEmpty(rel) || !Uri.TryCreate(themeUri, rel, out var url) || url.Scheme != Uri.UriSchemeHttps) return null;
        return url.ToString();
    }

    /// <summary>From the client configuration: the game's name, theme, and manifests for this region.</summary>
    internal static ProductConfig ReadProduct(JsonElement root, string product, string region, string country)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty($"keystone.products.{product}.patchlines.live", out var live) || live.ValueKind != JsonValueKind.Object
            || !live.TryGetProperty("platforms", out var platforms) || platforms.ValueKind != JsonValueKind.Object
            || !platforms.TryGetProperty("win", out var win) || win.ValueKind != JsonValueKind.Object
            || !win.TryGetProperty("configurations", out var configs) || configs.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"Riot configuration has no Windows patchline for {product}");
        var cfg = PickRegion(configs.EnumerateArray().ToList(), region);

        var md = live.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object
                 && m.TryGetProperty("default", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
        var name = Str(md, "full_name") ?? product;
        var theme = Str(md, "theme_manifest") ?? Str(md, "default_theme_manifest");

        // tags of the configuration, and those Riot gives by country
        var tags = new List<string>(AlwaysTags);
        tags.AddRange(Strings(cfg, "tags"));
        if (cfg.TryGetProperty("dynamic_tags", out var dynamic) && dynamic.ValueKind == JsonValueKind.Array)
            foreach (var t in dynamic.EnumerateArray())
            {
                if (t.ValueKind != JsonValueKind.Object || !t.TryGetProperty("heuristics", out var h) || h.ValueKind != JsonValueKind.Object) continue;
                // only rules Gamestash understands: a list of countries
                if (h.EnumerateObject().Any(p => p.Name != "countries")) continue;
                if (Strings(h, "countries").Contains(country, StringComparer.OrdinalIgnoreCase)) tags.AddRange(Strings(t, "tags"));
            }

        var artifacts = new List<ArtifactRef>();
        if (cfg.TryGetProperty("patch_artifacts", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var a in list.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object) continue;
                var id = Str(a, "id") ?? product;
                var own = tags.Concat(Strings(a, "tags")).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (Str(a, "type") == "patch_url" && Str(a, "patch_url") is { Length: > 0 } url)
                    artifacts.Add(new ArtifactRef(id, url, null, own));
                else if (Str(a, "type") == "patchsieve" && a.TryGetProperty("patchsieve", out var ps) && ps.ValueKind == JsonValueKind.Object)
                {
                    var p = ps.TryGetProperty("parameters", out var pp) ? pp : default;
                    if (Str(ps, "product") is not { } sp || Str(ps, "version_set") is not { } vs) continue;
                    var query = p.ValueKind == JsonValueKind.Object
                        ? string.Concat(p.EnumerateObject().Where(x => x.Value.ValueKind == JsonValueKind.String)
                            .Select(x => $"&q[{Uri.EscapeDataString(x.Name)}]={Uri.EscapeDataString(x.Value.GetString()!)}"))
                        : "";
                    artifacts.Add(new ArtifactRef(id, null,
                        $"https://sieve.services.riotcdn.net/api/v1/products/{Uri.EscapeDataString(sp)}/version-sets/{Uri.EscapeDataString(vs)}" + (query.Length > 0 ? "?" + query[1..] : ""), own));
                }
            }
        if (artifacts.Count == 0 && Str(cfg, "patch_url") is { Length: > 0 } single)
            artifacts.Add(new ArtifactRef(product, single, null, tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
        if (artifacts.Count == 0) throw new InvalidDataException($"Riot configuration names no manifest for {product}");
        // the languages Riot's client offers for the game here (none for games without language files)
        var locales = Locales(cfg) ?? Locales(live);
        return new ProductConfig(name, theme, artifacts, locales);
    }

    private static List<string>? Locales(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("locale_data", out var ld) && ld.ValueKind == JsonValueKind.Object
            ? Strings(ld, "available_locales").Where(l => Locale().IsMatch(l)).Distinct().ToList() is { Count: > 0 } list ? list : null
            : null;

    public IReadOnlyList<string>? LanguagesOf(PlatformTitle title) =>
        _releases.TryGetValue(title.Id, out var r) ? r.Info.Locales ?? [] : null;

    public async Task<IReadOnlyList<string>?> GroupsOfAsync(PlatformTitle title, CancellationToken ct)
    {
        var r = await ReleaseAsync(title.Id, fresh: false, ct);
        return r.Artifacts.Select(a => CacheGroups.Of(Key, a.Host, ManifestPath(a.Manifest))).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>The configuration for the region: "EUW", else what Riot calls Europe, else the default one.</summary>
    private static JsonElement PickRegion(List<JsonElement> configs, string region)
    {
        string[] wanted = [region, region + "1", "eu", "live-" + region + "1", "default"];
        foreach (var w in wanted)
            if (configs.FirstOrDefault(c => string.Equals(Str(c, "id"), w, StringComparison.OrdinalIgnoreCase)) is { ValueKind: JsonValueKind.Object } hit)
                return hit;
        return configs.FirstOrDefault() is { ValueKind: JsonValueKind.Object } first ? first : throw new InvalidDataException("Riot configuration has no regions");
    }

    /// <summary>The newest release in a version set: its manifest and version ("16.23.8418428").</summary>
    internal static (string Manifest, string Version) NewestRelease(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("releases", out var releases) || releases.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Riot release list is empty");
        var best = releases.EnumerateArray()
            .Select((r, index) =>
            {
                if (r.ValueKind != JsonValueKind.Object) return (Url: (string?)null, Parsed: ((Version Order, string Text)?)null, Index: index);
                var url = r.TryGetProperty("download", out var d) ? Str(d, "url") : null;
                string? label = null;
                if (r.TryGetProperty("release", out var rel) && rel.ValueKind == JsonValueKind.Object
                    && rel.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Object
                    && labels.TryGetProperty("riot:artifact_version_id", out var v) && v.ValueKind == JsonValueKind.Object
                    && v.TryGetProperty("values", out var vs) && vs.ValueKind == JsonValueKind.Array
                    && vs.GetArrayLength() > 0 && vs[0].ValueKind == JsonValueKind.String)
                    label = vs[0].GetString();
                return (Url: url, Parsed: ParseVersion(label), Index: index);
            })
            .Where(r => !string.IsNullOrEmpty(r.Url) && r.Parsed is not null)
            .OrderByDescending(r => r.Parsed!.Value.Order)
            .ThenByDescending(r => r.Index)
            .FirstOrDefault();
        if (best.Url is null) throw new InvalidDataException("Riot release list has no usable release");
        return (best.Url, best.Parsed!.Value.Text);
    }

    /// <summary>"16.23.8418428+branch…" → 16.23.8418428; "rls-18.6.0.5895859.Set18…" → 18.6.0.5895859; "6006946" → 6006946.</summary>
    internal static (Version Order, string Text)? ParseVersion(string? label)
    {
        if (string.IsNullOrEmpty(label)) return null;
        var s = label.Split('+')[0];
        if (s.StartsWith("rls-", StringComparison.Ordinal)) s = s[4..];
        var parts = s.Split('.').TakeWhile(p => p.Length > 0 && p.All(char.IsAsciiDigit)).Take(4).ToList();
        if (parts.Count == 0 || !parts.All(p => int.TryParse(p, out _))) return null;
        var text = string.Join('.', parts);
        return (Version.Parse(parts.Count == 1 ? text + ".0" : text), text);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IEnumerable<string> Strings(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)
            : [];

    /// <summary>"https://…/releases/C6D6240C704B9A8F.manifest" → "C6D6240C704B9A8F".</summary>
    internal static string IdOf(string manifestUrl) => Path.GetFileNameWithoutExtension(new Uri(manifestUrl).AbsolutePath);

    /// <summary>
    /// The plain host a manifest's bundles are on: Riot announces manifests on "lol.secure.dyn.riotcdn.net",
    /// the same files and the bundles lie on "lol.dyn.riotcdn.net", which PCs use through a cache.
    /// </summary>
    internal static string HostOf(string manifestUrl)
    {
        var host = new Uri(manifestUrl).Host.ToLowerInvariant().Replace(".secure.dyn.", ".dyn.", StringComparison.Ordinal);
        if (!host.EndsWith(".dyn.riotcdn.net", StringComparison.Ordinal)) throw new InvalidDataException($"Riot manifest on unexpected host {host}");
        return host;
    }

    public async Task<PlatformPlan> PlanAsync(PlatformTitle title, IReadOnlyList<string>? choices, CancellationToken ct)
    {
        var r = await ReleaseAsync(title.Id, fresh: false, ct);
        if (r.Version != title.Version) r = await ReleaseAsync(title.Id, fresh: true, ct);
        var inputs = new List<PlanInput>();
        var manifests = new List<PrefillItem>();
        foreach (var a in r.Artifacts)
        {
            var data = await ManifestAsync(a, ct);
            manifests.Add(new PrefillItem(a.Host, ManifestPath(a.Manifest), data.Length));
            inputs.Add(new PlanInput(PartName(a, r), RmanManifest.Parse(data), a.Host, a.Tags));
        }
        var plan = Plan(r.Version, inputs, choices);
        // the manifests belong to the version too (PCs that go through the cache fetch them from there)
        var allItems = manifests.Concat(plan.Items).ToList();
        var groups = allItems.Select(i => CacheGroups.Of(Key, i.Host, CacheFiles.UriOf(i.Path))).Distinct(StringComparer.Ordinal).ToList();
        return plan with { Items = allItems, Groups = groups };
    }

    private static string PartName(Artifact a, Release r) => a.Id switch
    {
        "league_client" => "League Client",
        _ => r.Name,
    };

    /// <summary>One manifest to plan with: the name of the part it is, and where its bundles are.</summary>
    internal sealed record PlanInput(string Part, RmanManifest Manifest, string Host, IReadOnlyList<string> Tags);

    /// <summary>
    /// The plan for a game's manifests: every file without a language or tag, the files of the PC's tags,
    /// and the files of the chosen languages. A chunk that several bundles hold is loaded from all of them:
    /// which one a PC picks isn't known, and it's a few percent more.
    /// </summary>
    internal static PlatformPlan Plan(string version, IReadOnlyList<PlanInput> inputs, IReadOnlyList<string>? choices)
    {
        var languages = inputs.SelectMany(i => i.Manifest.Languages.Select(l => l.Name)).Where(n => Locale().IsMatch(n))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var defaults = languages.Contains("de_DE") ? new[] { "de_DE" } : languages.Contains("en_US") ? ["en_US"] : languages.Take(1).ToArray();
        var chosen = LanguageCodes.Pick(choices ?? defaults, languages);
        if (chosen.Count == 0) chosen = [.. defaults];

        var bundles = new Dictionary<(string Host, ulong Id), (long Length, HashSet<long> Slices)>();
        var parts = new List<PlanPart>();
        long total = 0;
        foreach (var i in inputs)
        {
            var size = Add(i, chosen, bundles);
            parts.Add(new PlanPart(i.Part, size));
            total += size;
        }

        var items = bundles.OrderBy(b => b.Key.Host, StringComparer.Ordinal).ThenBy(b => b.Key.Id).Select(b =>
        {
            var size = b.Value.Slices.Sum(i => Math.Min(CacheStore.SliceSize, b.Value.Length - i * CacheStore.SliceSize));
            return new PrefillItem(b.Key.Host, $"{BundlePath}{b.Key.Id:X16}.bundle", size, SliceSpec.Format(b.Value.Slices));
        }).ToList();

        var options = languages.Select(l => new PlanOption(l, l, inputs.Sum(i => LanguageSize(i.Manifest, l)), defaults.Contains(l))).ToList();
        var groups = items.Select(i => CacheGroups.Of(Key, i.Host, CacheFiles.UriOf(i.Path)))
            .Concat(inputs.Select(i => CacheGroups.Of(Key, i.Host, BundlePath)))
            .Distinct(StringComparer.Ordinal).ToList();
        // parts in what loading costs (whole 1 MiB slices), so they add up to the game's size
        var download = items.Sum(i => i.Size);
        if (total > 0) parts = parts.Select(p => p with { Size = (long)Math.Round(p.Size * (double)download / total) }).ToList();
        return new PlatformPlan(version, true, items, groups, options, parts, total);
    }

    /// <summary>Adds what one manifest needs to the bundles to load; returns the bytes of its chunks.</summary>
    private static long Add(PlanInput input, IReadOnlyList<string> chosen, Dictionary<(string, ulong), (long Length, HashSet<long> Slices)> bundles)
    {
        var m = input.Manifest;
        var mask = m.Languages.Where(l => input.Tags.Contains(l.Name, StringComparer.OrdinalIgnoreCase) || chosen.Contains(l.Name, StringComparer.OrdinalIgnoreCase))
            .Aggregate(0UL, (acc, l) => acc | RmanManifest.FlagOf(l));
        var wanted = new HashSet<ulong>();
        foreach (var f in m.Files)
            if (f.LanguageFlags == 0 || (f.LanguageFlags & mask) != 0)
                wanted.UnionWith(f.ChunkIds);

        var sizes = new Dictionary<ulong, long>();
        foreach (var b in m.Bundles)
        {
            long at = 0;
            var length = b.Chunks.Sum(c => (long)c.CompressedSize);
            foreach (var c in b.Chunks)
            {
                if (c.CompressedSize > 0 && wanted.Contains(c.Id))
                {
                    if (!bundles.TryGetValue((input.Host, b.Id), out var entry)) bundles[(input.Host, b.Id)] = entry = (length, []);
                    for (var i = at / CacheStore.SliceSize; i <= (at + c.CompressedSize - 1) / CacheStore.SliceSize; i++) entry.Slices.Add(i);
                    sizes.TryAdd(c.Id, c.CompressedSize);
                }
                at += c.CompressedSize;
            }
        }
        return sizes.Values.Sum();
    }

    /// <summary>What one language adds: the chunks only its files have.</summary>
    private static long LanguageSize(RmanManifest m, string language)
    {
        var lang = m.Languages.FirstOrDefault(l => l.Name == language);
        if (lang is null) return 0;
        var flag = RmanManifest.FlagOf(lang);
        var chunks = m.Files.Where(f => (f.LanguageFlags & flag) != 0).SelectMany(f => f.ChunkIds).ToHashSet();
        var sizes = new Dictionary<ulong, long>();
        foreach (var c in m.Bundles.SelectMany(b => b.Chunks))
            if (chunks.Contains(c.Id)) sizes.TryAdd(c.Id, c.CompressedSize);
        return sizes.Values.Sum();
    }

    // ------------------------------------------------------------------ manifests
    /// <summary>Where a release manifest lies on the plain host ("/channels/public/releases/C6D6240C704B9A8F.manifest").</summary>
    internal static string ManifestPath(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            throw new InvalidDataException($"Riot manifest URL is invalid: {url}");
        if (u.AbsolutePath.Contains("..", StringComparison.Ordinal))
            throw new InvalidDataException($"Riot manifest path is invalid: {u.AbsolutePath}");
        var id = Path.GetFileNameWithoutExtension(u.AbsolutePath);
        if (id.Length != 16 || !id.All(char.IsAsciiHexDigit)) throw new InvalidDataException($"Riot manifest name {id} is unexpected");
        return u.AbsolutePath;
    }

    /// <summary>A release manifest, read through the cache. A manifest never changes under its id.</summary>
    private Task<byte[]> ManifestAsync(Artifact a, CancellationToken ct) =>
        files.GetAsync(Key, Key, a.Host, ManifestPath(a.Manifest), [.. Headers.Select(h => new KeyValuePair<string, string[]>(h.Key, [h.Value]))], 256L << 20, ct);
}
