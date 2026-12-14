using System.Buffers.Binary;
using System.Collections.Concurrent;
using Dapper;
using Gamestash.Data;
using Gamestash.Platforms;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Web;

namespace Gamestash.Blizzard;

/// <summary>A Battle.net game Gamestash knows: its name, the official page whose preview picture is its art, and its Steam app if it has one (for a portrait cover).</summary>
public sealed record BlizzardProduct(string Code, string Name, string? Page = null, int? SteamApp = null);

/// <summary>
/// Battle.net for the shared platform part. No account is needed: Blizzard's version servers and CDN are
/// open. Every game Gamestash knows is listed, the admin can add others by product code; Gamestash reads each build's download manifest and archive indexes
/// and loads the byte ranges of the CDN archives a Battle.net client fetches for a fresh install, with
/// the chosen languages, for Windows 64-bit.
/// </summary>
public sealed partial class BlizzardPlatform(Settings settings, IHttpClientFactory http, CacheFiles files, PlatformStore store, Db db, ILogger<BlizzardPlatform> log,
    IConfiguration? env = null, TimeProvider? time = null) : IGamePlatform, ICdnHostPool
{
    public const string Key = "blizzard";
    private const string ProductsKey = "blizzard.products";
    private const string RegionKey = "blizzard.region";
    private const string DefaultRegion = "eu";
    private static readonly TimeSpan BadHostCooldown = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MissingIndexTtl = TimeSpan.FromHours(6);

    public static readonly BlizzardProduct[] Known =
    [
        new("wow", "World of Warcraft", "https://worldofwarcraft.blizzard.com/de-de/"),
        new("wow_classic", "World of Warcraft Classic", "https://worldofwarcraft.blizzard.com/de-de/"),
        new("wow_classic_era", "World of Warcraft Classic Era", "https://worldofwarcraft.blizzard.com/de-de/"),
        new("pro", "Overwatch 2", "https://overwatch.blizzard.com/de-de/", 2357570),
        new("fenris", "Diablo IV", "https://diablo4.blizzard.com/de-de/", 2344520),
        new("osi", "Diablo II: Resurrected", "https://diablo2.blizzard.com/de-de/"),
        new("d3", "Diablo III", "https://diablo3.blizzard.com/de-de/"),
        new("anbs", "Diablo Immortal", "https://diabloimmortal.blizzard.com/de-de/"),
        new("hsb", "Hearthstone", "https://hearthstone.blizzard.com/de-de/"),
        new("hero", "Heroes of the Storm", "https://heroesofthestorm.blizzard.com/de-de/"),
        new("s2", "StarCraft II", "https://starcraft2.blizzard.com/de-de/"),
        new("s1", "StarCraft Remastered", "https://starcraft.blizzard.com/de-de/"),
        new("w3", "Warcraft III: Reforged", "https://warcraft3.blizzard.com/de-de/"),
        new("rtro", "Blizzard Arcade Collection"),
        new("wlby", "Crash Bandicoot 4", null, 1378990),
        new("auks", "Call of Duty", "https://www.callofduty.com/", 1938090),
    ];

    private readonly ConcurrentDictionary<string, (DateTimeOffset At, VersionInfo Info)> _versions = new();
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, string? Url)> _art = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _badHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _missingIndexes = new(StringComparer.Ordinal);
    private DateTimeOffset Now => (time ?? TimeProvider.System).GetUtcNow();

    internal string Region => ValidRegion(settings.Get<string>(RegionKey)) ?? ValidRegion(env?["GAMESTASH_BLIZZARD_REGION"]) ?? DefaultRegion;

    private static string? ValidRegion(string? value)
    {
        var r = value?.Trim().ToLowerInvariant();
        return !string.IsNullOrEmpty(r) && r.Length <= 10 && r.All(char.IsAsciiLetterOrDigit) ? r : null;
    }

    private sealed record VersionInfo(string BuildConfig, string CdnConfig, string? Name, string Path, IReadOnlyList<string> Hosts)
    {
        /// <summary>The version as shown and compared: Blizzard's name for it and the build ("12.1.5.70961 · 505802ef").</summary>
        public string Label => string.IsNullOrWhiteSpace(Name) ? BuildConfig : $"{Name} · {BuildConfig[..Math.Min(8, BuildConfig.Length)]}";
    }

    public string Service => Key;

    // products share their CDN folder (wow, wow_classic and wow_classic_era all use /tpr/wow)
    public bool SharedGroups => true;

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; } = [];

    // Battle.net spells them "deDE"; the game's own list replaces these once its download manifest is read
    public IReadOnlyList<string>? LanguagesOf(PlatformTitle title) => LanguageCodes.Common.Select(t => t.Replace("-", "")).ToList();

    private static readonly IReadOnlyList<KeyValuePair<string, string[]>> NoHeaders = [];

    public static string NameOf(string code) => Known.FirstOrDefault(p => p.Code == code)?.Name ?? code;

    public static bool IsKnown(string code) => Known.Any(k => k.Code == code);

    /// <summary>Games the admin added by product code, besides the known ones.</summary>
    public List<string> Products() => (settings.Get<List<string>>(ProductsKey) ?? []).Where(c => !IsKnown(c)).ToList();

    public void SetProducts(IEnumerable<string> codes) => settings.Set(ProductsKey, codes.Where(c => !IsKnown(c)).Distinct().Order(StringComparer.Ordinal).ToList());

    /// <summary>Every game listed: the known ones and the added ones.</summary>
    public IEnumerable<string> All() => Known.Select(k => k.Code).Concat(Products());

    public static bool ValidCode(string? code) => !string.IsNullOrWhiteSpace(code) && code.Length <= 32 && code.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public async Task<IReadOnlyList<PlatformTitle>> TitlesAsync(CancellationToken ct)
    {
        var titles = new List<PlatformTitle>();
        Exception? failed = null;
        foreach (var code in All())
        {
            var product = Known.FirstOrDefault(k => k.Code == code);
            var tall = product?.SteamApp is { } app ? $"https://shared.steamstatic.com/store_item_assets/steam/apps/{app}/library_600x900.jpg" : null;
            var wide = await ArtAsync(product, ct);
            try
            {
                var v = await VersionAsync(code, fresh: true, ct);
                titles.Add(new PlatformTitle(code, NameOf(code), tall, wide, v.Label, [], null));
            }
            catch (Exception e) when (e is HttpRequestException or InvalidDataException or TaskCanceledException or UpstreamException && !ct.IsCancellationRequested)
            {
                log.LogInformation("Battle.net {Product}: version not read: {Message}", code, e.Message);
                failed ??= e;
                // one game the version server doesn't answer for doesn't take the others away: it stays as it was
                // (a game added by hand stays listed even before its first version, rather than turning "gone")
                if (store.Game(Key, code) is { } known && (!string.IsNullOrEmpty(known.Version) || !IsKnown(code)))
                    titles.Add(new PlatformTitle(code, NameOf(code), tall, wide, known.Version ?? "", [], null));
            }
        }
        if (failed is not null && titles.Count == 0) throw failed;
        return titles;
    }

    [System.Text.RegularExpressions.GeneratedRegex("""<meta\s[^>]*?(?:property|name)\s*=\s*["']og:image["'][^>]*>""", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex OgTag();

    [System.Text.RegularExpressions.GeneratedRegex("""content\s*=\s*["']([^"']+)["']""", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex Content();

    /// <summary>The preview picture of a page (its og:image), as an absolute HTTPS URL.</summary>
    internal static string? OgImage(string html, Uri page)
    {
        var tag = OgTag().Match(html);
        if (!tag.Success || Content().Match(tag.Value) is not { Success: true } c) return null;
        var value = System.Net.WebUtility.HtmlDecode(c.Groups[1].Value.Trim());
        return Uri.TryCreate(page, value, out var url) && url.Scheme == Uri.UriSchemeHttps ? url.ToString() : null;
    }

    /// <summary>A game's picture from its official page, read once a week; the last one is kept if the page can't be read.</summary>
    private async Task<string?> ArtAsync(BlizzardProduct? product, CancellationToken ct)
    {
        if (product?.Page is not { } page) return null;
        if (_art.TryGetValue(product.Code, out var known) && DateTimeOffset.UtcNow - known.At < TimeSpan.FromDays(7)) return known.Url;
        var url = known.Url ?? store.Game(Key, product.Code)?.ImageWide;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, page);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (compatible; Gamestash)");
            using var res = await http.CreateClient(PlatformHttp.Name).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            res.EnsureSuccessStatusCode();
            // the tag is in the head: the first 512 KB are plenty
            await using var body = await res.Content.ReadAsStreamAsync(ct);
            var buf = new byte[512 * 1024];
            var n = 0;
            while (n < buf.Length && await body.ReadAsync(buf.AsMemory(n), ct) is var read and > 0) n += read;
            url = OgImage(System.Text.Encoding.UTF8.GetString(buf, 0, n), res.RequestMessage?.RequestUri ?? new Uri(page)) ?? url;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UpstreamException && !ct.IsCancellationRequested)
        {
            log.LogDebug("Battle.net page of {Product} not read: {Message}", product.Code, e.Message);
        }
        _art[product.Code] = (DateTimeOffset.UtcNow, url);
        return url;
    }

    /// <summary>The current build of a product and where its CDN files are.</summary>
    private async Task<VersionInfo> VersionAsync(string code, bool fresh, CancellationToken ct)
    {
        var region = Region;
        if (!fresh && _versions.TryGetValue(code, out var known) && Now - known.At < TimeSpan.FromMinutes(10)) return known.Info;
        var versions = Psv.Parse(await PatchAsync(code, "versions", region, ct));
        var cdns = Psv.Parse(await PatchAsync(code, "cdns", region, ct));
        var v = Pick(versions, "Region", region, "BuildConfig", "CDNConfig") ?? throw new InvalidDataException($"{code}: no versions");
        var cdn = Pick(cdns, "Name", region, "Path", "Hosts") ?? throw new InvalidDataException($"{code}: no CDN");
        var hosts = cdn["Hosts"].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(h => h.ToLowerInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (hosts.Length == 0) throw new InvalidDataException($"{code}: no CDN hosts");
        var info = new VersionInfo(v["BuildConfig"], v["CDNConfig"], v.GetValueOrDefault("VersionsName"), cdn["Path"].Trim('/'), hosts);
        _versions[code] = (Now, info);
        return info;
    }

    internal static Dictionary<string, string>? Pick(List<Dictionary<string, string>> rows, string column, string region, params string[] required)
    {
        var valid = rows.Where(r => required.All(col => !string.IsNullOrWhiteSpace(r.GetValueOrDefault(col)))).ToList();
        return valid.FirstOrDefault(r => string.Equals(r.GetValueOrDefault(column), region, StringComparison.OrdinalIgnoreCase))
            ?? valid.FirstOrDefault(r => string.Equals(r.GetValueOrDefault(column), "us", StringComparison.OrdinalIgnoreCase))
            ?? valid.FirstOrDefault();
    }

    /// <summary>The version server's tables; the newer HTTPS one first, the classic one on port 1119 as fallback.</summary>
    private async Task<string> PatchAsync(string code, string table, string region, CancellationToken ct)
    {
        var client = http.CreateClient(PlatformHttp.Name);
        try
        {
            return await client.GetStringAsync($"https://{region}.version.battle.net/v2/products/{code}/{table}", ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UpstreamException && !ct.IsCancellationRequested)
        {
            return await client.GetStringAsync($"http://{region}.patch.battle.net:1119/{code}/{table}", ct);
        }
    }

    private static string DataPath(string path, string hash, string kind = "data") => $"/{path}/{kind}/{hash[..2]}/{hash[2..4]}/{hash}";

    public string? PickHost(string gameId, string defaultHost, IReadOnlySet<string> failedHosts)
    {
        var now = Now;
        IEnumerable<string> candidates = _versions.TryGetValue(gameId, out var entry) ? [.. entry.Info.Hosts, defaultHost] : [defaultHost];
        var available = candidates
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(h => !failedHosts.Contains(h))
            .ToList();
        if (available.Count == 0) return null;
        return available.FirstOrDefault(h => !_badHosts.TryGetValue(h, out var until) || until <= now)
            ?? available.OrderBy(h => _badHosts.TryGetValue(h, out var until) ? until : DateTimeOffset.MinValue).First();
    }

    public void ReportFailure(string host, int? statusCode)
    {
        if (string.IsNullOrWhiteSpace(host)) return;
        // 404 may be file-specific; only deprioritize the host globally on connection/server/auth errors
        if (statusCode is null or 401 or 403 or 408 or 429 or >= 500)
            _badHosts[host.ToLowerInvariant()] = Now + BadHostCooldown;
    }

    private IEnumerable<string> OrderedHosts(VersionInfo v)
    {
        var now = Now;
        var healthy = v.Hosts.Where(h => !_badHosts.TryGetValue(h, out var until) || until <= now);
        var degraded = v.Hosts.Where(h => _badHosts.TryGetValue(h, out var until) && until > now)
            .OrderBy(h => _badHosts.GetValueOrDefault(h));
        return healthy.Concat(degraded);
    }

    private async Task<byte[]> GetAsync(VersionInfo v, string pathAndQuery, long max, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var host in OrderedHosts(v))
        {
            try
            {
                return await files.GetAsync(Key, Key, host, pathAndQuery, NoHeaders, max, ct);
            }
            catch (Exception e) when (e is CacheFileException or HttpRequestException or IOException or UpstreamException
                                      || (e is TaskCanceledException && !ct.IsCancellationRequested))
            {
                last = e;
                ReportFailure(host, (e as CacheFileException)?.Status);
                log.LogDebug("Battle.net {Path} from {Host} failed: {Message}", pathAndQuery, host, e.Message);
            }
        }
        throw last!;
    }

    private async Task<byte[]?> TryGetOptionalAsync(VersionInfo v, string pathAndQuery, long max, CancellationToken ct)
    {
        if (files.TryCached(Key, pathAndQuery, max) is { } cached) return cached;
        try
        {
            return await GetAsync(v, pathAndQuery, max, ct);
        }
        catch (Exception e) when (e is CacheFileException or HttpRequestException or IOException or UpstreamException
                                  || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            log.LogDebug("Battle.net optional {Path} not read: {Message}", pathAndQuery, e.Message);
            return null;
        }
    }

    public async Task<IReadOnlyList<string>?> GroupsOfAsync(PlatformTitle title, CancellationToken ct)
    {
        var v = await VersionAsync(title.Id, fresh: false, ct);
        return [CacheGroups.Of(Key, v.Hosts[0], DataPath(v.Path, v.BuildConfig, "config"))];
    }

    private bool IsKnownMissingIndex(string path) =>
        _missingIndexes.TryGetValue(path, out var until) && until > Now;

    private async Task<List<PrefillItem>> FilterMissingIndexesAsync(string gameId, VersionInfo v, List<PrefillItem> missingIndexes, CancellationToken ct)
    {
        if (missingIndexes.Count == 0 || missingIndexes.Count > 20) return missingIndexes;
        if (store.Game(Key, gameId)?.StageJob is not { } stageJobId) return missingIndexes;
        using var c = db.Open();
        var job = c.QuerySingleOrDefault<(string State, long ItemsDone, long ItemsFailed)>(
            "SELECT state, items_done, items_failed FROM prefill_jobs WHERE id = @stageJobId",
            new { stageJobId });
        if (job.State != JobStates.Done || job.ItemsFailed <= 0) return missingIndexes;

        // Stage 1 finished with partial index failures: probe the few remaining indexes directly across CDN hosts.
        // Indexes that return 404/410 on all mirrors are marked missing so Stage 2 isn't blocked forever;
        // transient errors stay in stillMissing for Stage 1 retry.
        var stillMissing = new List<PrefillItem>();
        var now = Now;
        foreach (var idx in missingIndexes)
        {
            if (files.TryCached(Key, idx.Path, 64 << 20) is not null) continue;
            try
            {
                await GetAsync(v, idx.Path, 64 << 20, ct);
            }
            catch (CacheFileException e) when (e.Status is 404 or 410)
            {
                _missingIndexes[idx.Path] = now + MissingIndexTtl;
            }
            catch (Exception e) when (e is CacheFileException or HttpRequestException or IOException or UpstreamException
                                      || (e is TaskCanceledException && !ct.IsCancellationRequested))
            {
                stillMissing.Add(idx);
            }
        }
        return stillMissing;
    }

    public async Task<PlatformPlan> PlanAsync(PlatformTitle title, IReadOnlyList<string>? choices, CancellationToken ct)
    {
        var v = await VersionAsync(title.Id, fresh: false, ct);
        var build = TactConfig.Parse(System.Text.Encoding.UTF8.GetString(await GetAsync(v, DataPath(v.Path, v.BuildConfig, "config"), 1 << 20, ct)));
        var cdn = TactConfig.Parse(System.Text.Encoding.UTF8.GetString(await GetAsync(v, DataPath(v.Path, v.CdnConfig, "config"), 8 << 20, ct)));
        var downloadKey = build.EKey("download") ?? throw new InvalidDataException($"{title.Id}: build has no download manifest");
        var manifest = DownloadManifest.Parse(Blte.Decode(await GetAsync(v, DataPath(v.Path, downloadKey), 1L << 30, ct)));
        var host = PickHost(title.Id, v.Hosts[0], new HashSet<string>()) ?? v.Hosts[0];

        var locales = manifest.Locales();
        var available = locales.Select(l => l.Locale).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var defaults = available.Contains("deDE") ? new[] { "deDE" } : available.Contains("enUS") ? ["enUS"] : available.Take(1).ToArray();
        var chosen = LanguageCodes.Pick(choices ?? defaults, available);
        if (chosen.Count == 0) chosen = [.. defaults];
        var options = locales.OrderBy(l => l.Locale, StringComparer.Ordinal)
            .Select(l => new PlanOption(l.Locale, l.Locale, l.Size, defaults.Contains(l.Locale))).ToList();

        var selected = manifest.Select(chosen, region: Region.ToUpperInvariant());
        var wanted = new Dictionary<UInt128, long>();
        foreach (var i in selected) wanted.TryAdd(manifest.Entries[i].EKey, manifest.Entries[i].Size);
        var size = wanted.Values.Sum();

        // the files every install needs besides the game data: configs, manifests, archive indexes
        var meta = new List<PrefillItem>
        {
            new(host, DataPath(v.Path, v.BuildConfig, "config"), 0),
            new(host, DataPath(v.Path, v.CdnConfig, "config"), 0),
            new(host, DataPath(v.Path, downloadKey), build.ESize("download-size") ?? 0),
        };
        foreach (var k in new[] { "encoding", "install", "size" })
            if (build.EKey(k) is { } ek) meta.Add(new PrefillItem(host, DataPath(v.Path, ek), build.ESize($"{k}-size") ?? 0));
        var archives = cdn["archives"];
        var indexSizes = cdn["archives-index-size"];
        var indexes = archives.Select((a, i) => new PrefillItem(host, DataPath(v.Path, a) + ".index",
            i < indexSizes.Count && long.TryParse(indexSizes[i], out var s) ? s : 0)).ToList();
        var fileIndexPath = cdn.First("file-index") is { } fi ? DataPath(v.Path, fi) + ".index" : null;
        if (fileIndexPath is not null)
            meta.Add(new PrefillItem(host, fileIndexPath, long.TryParse(cdn.First("file-index-size"), out var fs) ? fs : 0));

        var missingIndexes = indexes.Where(x => files.TryCached(Key, x.Path, 64 << 20) is null && !IsKnownMissingIndex(x.Path)).ToList();
        missingIndexes = await FilterMissingIndexesAsync(title.Id, v, missingIndexes, ct);
        var parts = new List<PlanPart> { new(title.Name, size) };
        if (missingIndexes.Count > 0)
        {
            var stageItems = meta.Concat(missingIndexes).ToList();
            var stageGroups = stageItems.Select(i => CacheGroups.Of(Key, i.Host, CacheFiles.UriOf(i.Path))).Distinct(StringComparer.Ordinal).ToList();
            // the ranges can only be worked out from the indexes: those come first
            log.LogInformation("Battle.net {Product}: {Count} archive indexes to load first", title.Id, missingIndexes.Count);
            return new PlatformPlan(title.Version, false, stageItems, stageGroups, options, parts, size);
        }

        // which archive holds each wanted file, and where
        var slices = new Dictionary<int, HashSet<long>>();
        var inArchive = new HashSet<UInt128>();
        var keys = wanted.Keys.ToHashSet();
        for (var a = 0; a < archives.Count; a++)
        {
            if (files.TryCached(Key, DataPath(v.Path, archives[a]) + ".index", 64 << 20) is not { } data) continue;
            var archive = a;
            ArchiveIndex.Find(data, keys, (key, offset, length) =>
            {
                if (!inArchive.Add(key)) return;
                if (!slices.TryGetValue(archive, out var set)) slices[archive] = set = [];
                for (var idx = offset / CacheStore.SliceSize; idx <= (offset + Math.Max(1, length) - 1) / CacheStore.SliceSize; idx++) set.Add(idx);
            }, manifest.KeySize);
        }

        // For keySize < 16, loose unarchived files need their full 16-byte EKey from file-index (or encoding fallback).
        Dictionary<UInt128, UInt128>? resolvedLoose = null;
        if (manifest.KeySize < 16)
        {
            var unresolved = wanted.Keys.Where(k => !inArchive.Contains(k)).ToHashSet();
            if (unresolved.Count > 0)
            {
                resolvedLoose = new Dictionary<UInt128, UInt128>();
                if (fileIndexPath is not null && await TryGetOptionalAsync(v, fileIndexPath, 64 << 20, ct) is { } fiData)
                {
                    try
                    {
                        ArchiveIndex.Find(fiData, unresolved, (masked, full, _, _) => resolvedLoose.TryAdd(masked, full), manifest.KeySize);
                    }
                    catch (InvalidDataException e)
                    {
                        log.LogDebug("Battle.net file-index for {Product} unreadable: {Message}", title.Id, e.Message);
                    }
                }
                if (resolvedLoose.Count < unresolved.Count && build.EKey("encoding") is { } encKey)
                {
                    var still = unresolved.Where(k => !resolvedLoose.ContainsKey(k)).ToHashSet();
                    if (still.Count > 0 && await TryGetOptionalAsync(v, DataPath(v.Path, encKey), 512 << 20, ct) is { } encRaw)
                    {
                        try
                        {
                            var encDecoded = Blte.Decode(encRaw);
                            foreach (var (masked, full) in EncodingTable.FindEKeys(encDecoded, still, manifest.KeySize))
                                resolvedLoose.TryAdd(masked, full);
                        }
                        catch (InvalidDataException e)
                        {
                            log.LogDebug("Battle.net encoding table for {Product} unreadable: {Message}", title.Id, e.Message);
                        }
                    }
                }
            }
        }

        var items = new List<PrefillItem>(meta.Count + indexes.Count + slices.Count);
        items.AddRange(meta);
        items.AddRange(indexes.Where(x => !IsKnownMissingIndex(x.Path)));
        foreach (var (a, set) in slices)
            items.Add(new PrefillItem(host, DataPath(v.Path, archives[a]), set.Count * (long)CacheStore.SliceSize, SliceSpec.Format(set)));
        // not in any archive: a loose file under its full 16-byte key
        foreach (var (key, length) in wanted)
        {
            if (inArchive.Contains(key)) continue;
            if (manifest.KeySize >= 16)
                items.Add(new PrefillItem(host, DataPath(v.Path, Hex(key)), length));
            else if (resolvedLoose is not null && resolvedLoose.TryGetValue(key, out var fullKey))
                items.Add(new PrefillItem(host, DataPath(v.Path, Hex(fullKey)), length));
            else
                log.LogDebug("Battle.net {Product}: loose key {Key} could not be resolved to 16 bytes", title.Id, Hex(key));
        }
        var groups = items.Select(i => CacheGroups.Of(Key, i.Host, CacheFiles.UriOf(i.Path))).Distinct(StringComparer.Ordinal).ToList();
        // the part shows what loading costs (whole slices of the archives), the same number as the game's size
        return new PlatformPlan(title.Version, true, items, groups, options, [new PlanPart(title.Name, items.Sum(i => i.Size))], size);
    }

    private static string Hex(UInt128 key)
    {
        Span<byte> b = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(b, key);
        return Convert.ToHexStringLower(b);
    }
}
