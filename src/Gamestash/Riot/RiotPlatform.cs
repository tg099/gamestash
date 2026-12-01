using System.Text.Json;
using Gamestash.Platforms;
using Gamestash.Prefill;
using Gamestash.Proxy;

namespace Gamestash.Riot;

/// <summary>
/// League of Legends for the shared platform part. No account is needed: Riot's client configuration,
/// release list and CDN are open. A PC installs two things: the League client (its manifest comes with
/// the region's configuration) and the game (newest release of the region's version set). Each release
/// manifest lists bundles on lol.dyn.riotcdn.net; a PC fetches the chunks it needs from them with range
/// requests, so Gamestash loads the 1 MiB slices of the bundles those chunks lie in.
/// </summary>
public sealed class RiotPlatform(CacheFiles files, IHttpClientFactory http, ILogger<RiotPlatform> log) : IGamePlatform
{
    public const string Key = "riot";
    public const string League = "league_of_legends";
    private const string Region = "EUW";
    private const string BundleHost = "lol.dyn.riotcdn.net";
    private const string BundlePath = "/channels/public/bundles/";
    private const string ReleasePath = "/channels/public/releases/";
    private const string ConfigUrl = "https://clientconfig.rpg.riotgames.com/api/v1/config/public?namespace=keystone.products.league_of_legends.patchlines";

    /// <summary>The tag Riot's configuration gives the game's Windows files; manifests list it next to the languages.</summary>
    private const string PlatformTag = "windows";

    private readonly Lock _lock = new();
    private (DateTimeOffset At, Release Info)? _release;

    /// <summary>What a PC installs right now: the client's and the game's manifest.</summary>
    internal sealed record Release(string ClientManifest, string GameManifest, string GameVersion)
    {
        public string Version => $"{GameVersion} · {IdOf(ClientManifest)}";
    }

    public string Service => Key;

    // all of Riot's bundles lie in one folder, shared between versions
    public bool SharedGroups => true;

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; } = [new("User-Agent", "RiotNetwork/1.0.0")];

    public async Task<IReadOnlyList<PlatformTitle>> TitlesAsync(CancellationToken ct)
    {
        var r = await ReleaseAsync(fresh: true, ct);
        return [new PlatformTitle(League, "League of Legends", null, null, r.Version, [], null)];
    }

    private async Task<Release> ReleaseAsync(bool fresh, CancellationToken ct)
    {
        lock (_lock)
            if (!fresh && _release is { } known && DateTimeOffset.UtcNow - known.At < TimeSpan.FromMinutes(10)) return known.Info;
        var client = http.CreateClient(PlatformHttp.Name);
        using var cfg = JsonDocument.Parse(await client.GetStringAsync(ConfigUrl, ct));
        var (clientManifest, sieveUrl, fallbackGame) = ReadConfig(cfg.RootElement, Region);
        string gameManifest, gameVersion;
        try
        {
            using var sieve = JsonDocument.Parse(await client.GetStringAsync(sieveUrl, ct));
            (gameManifest, gameVersion) = NewestRelease(sieve.RootElement);
        }
        catch (Exception e) when (fallbackGame is not null && e is HttpRequestException or JsonException or InvalidDataException)
        {
            log.LogInformation("Riot: release list not read ({Message}), using the configured game manifest", e.Message);
            (gameManifest, gameVersion) = (fallbackGame, IdOf(fallbackGame));
        }
        var info = new Release(clientManifest, gameManifest, gameVersion);
        lock (_lock) _release = (DateTimeOffset.UtcNow, info);
        return info;
    }

    /// <summary>From the client configuration: the League client's manifest, where to ask for the game's releases, and the older fixed game manifest.</summary>
    internal static (string Client, string SieveUrl, string? FallbackGame) ReadConfig(JsonElement root, string region)
    {
        if (!root.TryGetProperty("keystone.products.league_of_legends.patchlines.live", out var live)
            || !live.TryGetProperty("platforms", out var platforms) || !platforms.TryGetProperty("win", out var win)
            || !win.TryGetProperty("configurations", out var configs) || configs.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Riot configuration has no League patchline");
        var list = configs.EnumerateArray().ToList();
        var cfg = list.FirstOrDefault(c => Str(c, "id") == region);
        if (cfg.ValueKind == JsonValueKind.Undefined) cfg = list.FirstOrDefault(c => Str(c, "id") is "EUW1" or "NA" or "NA1");
        if (cfg.ValueKind == JsonValueKind.Undefined) cfg = list.FirstOrDefault();
        if (cfg.ValueKind == JsonValueKind.Undefined) throw new InvalidDataException("Riot configuration has no regions");

        string? client = null, sieve = null, fallback = null;
        if (cfg.TryGetProperty("patch_artifacts", out var artifacts) && artifacts.ValueKind == JsonValueKind.Array)
            foreach (var a in artifacts.EnumerateArray())
            {
                if (Str(a, "id") == "league_client" && Str(a, "patch_url") is { Length: > 0 } u) client = u;
                if (Str(a, "id") == "game_client" && Str(a, "type") == "patchsieve" && a.TryGetProperty("patchsieve", out var ps))
                {
                    var p = ps.TryGetProperty("parameters", out var pp) ? pp : default;
                    sieve = $"https://sieve.services.riotcdn.net/api/v1/products/{Uri.EscapeDataString(Str(ps, "product") ?? "lol")}"
                        + $"/version-sets/{Uri.EscapeDataString(Str(ps, "version_set") ?? "EUW1")}"
                        + $"?q[artifact_type_id]={Uri.EscapeDataString(Str(p, "artifact_type_id") ?? "lol-game-client")}"
                        + $"&q[platform]={Uri.EscapeDataString(Str(p, "platform") ?? "windows")}";
                }
            }
        client ??= Str(cfg, "patch_url");
        if (cfg.TryGetProperty("secondary_patchlines", out var secondary) && secondary.ValueKind == JsonValueKind.Array)
            fallback = secondary.EnumerateArray().Where(s => Str(s, "id") == "game_patch").Select(s => Str(s, "url")).FirstOrDefault(u => !string.IsNullOrEmpty(u));
        if (string.IsNullOrEmpty(client)) throw new InvalidDataException("Riot configuration names no League client manifest");
        sieve ??= "https://sieve.services.riotcdn.net/api/v1/products/lol/version-sets/EUW1?q[artifact_type_id]=lol-game-client&q[platform]=windows";
        return (client, sieve, fallback);
    }

    /// <summary>The newest game release in a version set: its manifest and version ("16.23.8418428").</summary>
    internal static (string Manifest, string Version) NewestRelease(JsonElement root)
    {
        if (!root.TryGetProperty("releases", out var releases) || releases.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Riot release list is empty");
        var best = releases.EnumerateArray()
            .Select(r =>
            {
                var url = r.TryGetProperty("download", out var d) ? Str(d, "url") : null;
                string? label = null;
                if (r.TryGetProperty("release", out var rel) && rel.TryGetProperty("labels", out var labels)
                    && labels.TryGetProperty("riot:artifact_version_id", out var v) && v.TryGetProperty("values", out var vs) && vs.GetArrayLength() > 0)
                    label = vs[0].GetString();
                return (Url: url, Label: label, Parsed: ParseVersion(label));
            })
            .Where(r => !string.IsNullOrEmpty(r.Url) && r.Parsed is not null)
            .OrderByDescending(r => r.Parsed)
            .FirstOrDefault();
        if (best.Url is null) throw new InvalidDataException("Riot release list has no usable release");
        return (best.Url, best.Parsed!.ToString());
    }

    /// <summary>"16.23.8418428+branch…" → 16.23.8418428.</summary>
    internal static Version? ParseVersion(string? label)
    {
        if (string.IsNullOrEmpty(label)) return null;
        var s = label.Split('+')[0];
        if (s.StartsWith("rls-", StringComparison.Ordinal)) s = s[4..];
        return Version.TryParse(string.Join('.', s.Split('.').Take(4)), out var v) ? v : null;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>"https://…/releases/C6D6240C704B9A8F.manifest" → "C6D6240C704B9A8F".</summary>
    internal static string IdOf(string manifestUrl) => Path.GetFileNameWithoutExtension(new Uri(manifestUrl).AbsolutePath);

    public async Task<PlatformPlan> PlanAsync(PlatformTitle title, IReadOnlyList<string>? choices, CancellationToken ct)
    {
        var r = await ReleaseAsync(fresh: false, ct);
        if (r.Version != title.Version) r = await ReleaseAsync(fresh: true, ct);
        var clientData = await ManifestAsync(r.ClientManifest, ct);
        var gameData = await ManifestAsync(r.GameManifest, ct);
        var plan = Plan(r.Version, RmanManifest.Parse(clientData), RmanManifest.Parse(gameData), choices);
        // the manifests belong to the version too (PCs that go through the cache fetch them from there)
        return plan with
        {
            Items = [new(BundleHost, ManifestPath(r.ClientManifest), clientData.Length), new(BundleHost, ManifestPath(r.GameManifest), gameData.Length), .. plan.Items],
        };
    }

    /// <summary>
    /// The plan for both manifests: every file without a language, the game's Windows files, and the files
    /// of the chosen languages. A chunk that several bundles hold is loaded from all of them: which one a
    /// PC picks isn't known, and it's a few percent more.
    /// </summary>
    internal static PlatformPlan Plan(string version, RmanManifest client, RmanManifest game, IReadOnlyList<string>? choices)
    {
        var languages = game.Languages.Select(l => l.Name).Concat(client.Languages.Select(l => l.Name))
            .Where(n => n != PlatformTag).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        var defaults = languages.Contains("de_DE") ? new[] { "de_DE" } : languages.Contains("en_US") ? ["en_US"] : languages.Take(1).ToArray();
        var chosen = (choices ?? defaults).Where(c => languages.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
        if (chosen.Count == 0) chosen = [.. defaults];

        var bundles = new Dictionary<ulong, (long Length, HashSet<long> Slices, long Bytes)>();
        long clientSize = Add(client, chosen, bundles);
        long gameSize = Add(game, chosen, bundles);

        var items = bundles.OrderBy(b => b.Key).Select(b =>
        {
            var size = b.Value.Slices.Sum(i => Math.Min(CacheStore.SliceSize, b.Value.Length - i * CacheStore.SliceSize));
            return new PrefillItem(BundleHost, $"{BundlePath}{b.Key:X16}.bundle", size, SliceSpec.Format(b.Value.Slices));
        }).ToList();

        var options = languages.Select(l => new PlanOption(l, l, LanguageSize(client, l) + LanguageSize(game, l), defaults.Contains(l))).ToList();
        var parts = new List<PlanPart> { new("League Client", clientSize), new("League of Legends", gameSize) };
        return new PlatformPlan(version, true, items, [BundleHost], options, parts, clientSize + gameSize);
    }

    /// <summary>Adds what one manifest needs to the bundles to load; returns the bytes of its chunks.</summary>
    private static long Add(RmanManifest m, IReadOnlyList<string> chosen, Dictionary<ulong, (long Length, HashSet<long> Slices, long Bytes)> bundles)
    {
        var mask = m.Languages.Where(l => l.Name == PlatformTag || chosen.Contains(l.Name, StringComparer.OrdinalIgnoreCase))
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
                    if (!bundles.TryGetValue(b.Id, out var entry)) bundles[b.Id] = entry = (length, [], 0);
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
        var lang = m.Languages.FirstOrDefault(l => string.Equals(l.Name, language, StringComparison.OrdinalIgnoreCase));
        if (lang is null) return 0;
        var flag = RmanManifest.FlagOf(lang);
        var chunks = m.Files.Where(f => f.LanguageFlags != 0 && (f.LanguageFlags & flag) != 0).SelectMany(f => f.ChunkIds).ToHashSet();
        var sizes = new Dictionary<ulong, long>();
        foreach (var c in m.Bundles.SelectMany(b => b.Chunks))
            if (chunks.Contains(c.Id)) sizes.TryAdd(c.Id, c.CompressedSize);
        return sizes.Values.Sum();
    }

    // ------------------------------------------------------------------ manifests
    /// <summary>Where a release manifest lies on the bundle host ("/channels/public/releases/C6D6240C704B9A8F.manifest").</summary>
    internal static string ManifestPath(string url)
    {
        var id = IdOf(url);
        if (id.Length != 16 || !id.All(char.IsAsciiHexDigit)) throw new InvalidDataException($"Riot manifest name {id} is unexpected");
        return ReleasePath + id.ToUpperInvariant() + ".manifest";
    }

    /// <summary>
    /// A release manifest, read through the cache: Riot announces them on its HTTPS host, the same files
    /// lie on the plain one. A manifest never changes under its id.
    /// </summary>
    private Task<byte[]> ManifestAsync(string url, CancellationToken ct) =>
        files.GetAsync(Key, Key, BundleHost, ManifestPath(url), [.. Headers.Select(h => new KeyValuePair<string, string[]>(h.Key, [h.Value]))], 256L << 20, ct);
}
