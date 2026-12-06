using System.Collections.Frozen;
using System.Text.Json;

namespace Gamestash.Proxy;

/// <summary>
/// Which platform a host belongs to, from the community list uklans/cache-domains (the same list the
/// LanCache DNS uses). Ships with a snapshot; refreshed from GitHub once a week and kept in the data folder.
/// </summary>
public sealed class CacheDomains(GamestashConfig config, IHttpClientFactory http, ILogger<CacheDomains> log) : BackgroundService
{
    private const string Raw = "https://raw.githubusercontent.com/uklans/cache-domains/master/";
    private static readonly TimeSpan Every = TimeSpan.FromDays(7);
    private volatile Matcher _matcher = Matcher.From(LoadSnapshot(config));

    /// <summary>The platform of a host ("steam", "blizzard" …) or null if it isn't on the list.</summary>
    public string? ServiceOf(string host) => _matcher.Find(host);

    public IReadOnlyCollection<string> Services => _matcher.Services;

    /// <summary>Every platform with its domains as listed ("*.cdn.blizzard.com" for wildcards).</summary>
    public IReadOnlyDictionary<string, string[]> Lists => _matcher.Lists;

    private string CachedFile => Path.Combine(config.DataDir, "cache-domains.json");

    private static Dictionary<string, string[]> LoadSnapshot(GamestashConfig config)
    {
        var cached = Path.Combine(config.DataDir, "cache-domains.json");
        if (File.Exists(cached))
        {
            try
            {
                // a damaged or emptied file would leave every host uncached: then the snapshot below
                if (Clean(JsonSerializer.Deserialize<Dictionary<string, string[]>?>(File.ReadAllText(cached))) is { } map) return map;
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                // fall back to the snapshot below
            }
        }
        using var s = typeof(CacheDomains).Assembly.GetManifestResourceStream("cache-domains.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string[]>>(s)!;
    }

    /// <summary>The list without blank entries and platforms without domains; null if Steam isn't on it, then it's no list worth using.</summary>
    private static Dictionary<string, string[]>? Clean(Dictionary<string, string[]>? map)
    {
        if (map is null) return null;
        var clean = new Dictionary<string, string[]>();
        foreach (var (service, domains) in map)
        {
            var list = (domains ?? []).Where(d => !string.IsNullOrWhiteSpace(d)).ToArray();
            if (service.Length > 0 && list.Length > 0) clean[service] = list;
        }
        return clean.ContainsKey("steam") ? clean : null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var age = File.Exists(CachedFile) ? DateTime.UtcNow - File.GetLastWriteTimeUtc(CachedFile) : Every;
        // a file time in the future (the clock was wrong) counts as fresh, not as weeks of waiting
        var wait = age < TimeSpan.Zero ? Every : Every - age;
        await Task.Delay(wait < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait > Every ? Every : wait, stoppingToken);
        using var timer = new PeriodicTimer(Every);
        do
        {
            try
            {
                await RefreshAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(e, "Cache domain list not refreshed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            var client = http.CreateClient(nameof(CacheDomains));
            using var index = JsonDocument.Parse(await client.GetStringAsync(Raw + "cache_domains.json", ct));
            var map = new Dictionary<string, string[]>();
            foreach (var svc in index.RootElement.GetProperty("cache_domains").EnumerateArray())
            {
                var domains = new List<string>();
                foreach (var file in svc.GetProperty("domain_files").EnumerateArray())
                {
                    var text = await client.GetStringAsync(Raw + file.GetString(), ct);
                    domains.AddRange(text.Split('\n').Select(l => l.Trim().ToLowerInvariant()).Where(l => l.Length > 0 && !l.StartsWith('#')));
                }
                map[svc.GetProperty("name").GetString()!] = [.. domains.Distinct().Order()];
            }
            // the list on GitHub changed its layout or lost most platforms: keep the one that works
            if (Clean(map) is not { } clean || clean.Count < _matcher.Services.Count / 2)
            {
                log.LogWarning("Cache domain list not refreshed: the new list has only {New} usable platforms (now {Old})", Clean(map)?.Count ?? 0, _matcher.Services.Count);
                return;
            }
            map = clean;
            _matcher = Matcher.From(map);
            // written next to it, then swapped: a crash halfway leaves the old file, never half a file
            var temp = CachedFile + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(map), ct);
            File.Move(temp, CachedFile, overwrite: true);
            log.LogInformation("Cache domain list refreshed: {Services} platforms", map.Count);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException
                                       or IOException or UnauthorizedAccessException)
        {
            if (ct.IsCancellationRequested) throw;
            log.LogInformation("Cache domain list not refreshed: {Message}", e.Message);
        }
    }

    private sealed class Matcher(FrozenDictionary<string, string> exact, FrozenDictionary<string, string> wildcard, IReadOnlyCollection<string> services, IReadOnlyDictionary<string, string[]> lists)
    {
        public IReadOnlyCollection<string> Services => services;
        public IReadOnlyDictionary<string, string[]> Lists => lists;

        public static Matcher From(Dictionary<string, string[]> map)
        {
            var exact = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var wild = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (service, domains) in map)
                foreach (var d in domains)
                {
                    if (d.StartsWith("*.")) wild.TryAdd(d[2..], service);
                    else exact.TryAdd(d, service);
                }
            return new Matcher(exact.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase), wild.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase), map.Keys.ToArray(), map.ToFrozenDictionary());
        }

        public string? Find(string host)
        {
            host = host.TrimEnd('.');
            if (exact.TryGetValue(host, out var s)) return s;
            // "*.cdn.blizzard.com" covers "eu.cdn.blizzard.com" and deeper
            for (var i = host.IndexOf('.'); i >= 0; i = host.IndexOf('.', i + 1))
                if (wildcard.TryGetValue(host[(i + 1)..], out s)) return s;
            return null;
        }
    }
}
