namespace Gamestash;

/// <summary>Settings from the environment (GAMESTASH_*). The Docker image sets the container defaults.</summary>
public sealed record GamestashConfig(
    string DataDir,
    string WebDir,
    int WebPort,
    string Version,
    string UpdateRepo,
    bool UpdateCheck,
    string CacheDir,
    long CacheMaxBytes,
    int CachePort,
    int HttpsPort,
    IReadOnlyList<string> UpstreamDns,
    int DnsPort = 53)
{
    public string Source => $"https://github.com/{UpdateRepo}";

    public static GamestashConfig From(IConfiguration c) => new(
        DataDir: Path.GetFullPath(c["GAMESTASH_DATA_DIR"] ?? "data"),
        WebDir: Path.GetFullPath(c["GAMESTASH_WEB_DIR"] ?? Path.Combine(AppContext.BaseDirectory, "wwwroot")),
        WebPort: Int(c["GAMESTASH_WEB_PORT"], 8080),
        Version: c["GAMESTASH_VERSION"] is { Length: > 0 } v ? v : "dev",
        UpdateRepo: c["GAMESTASH_UPDATE_REPO"] is { Length: > 0 } r ? r : "tg099/gamestash",
        UpdateCheck: !string.Equals(c["GAMESTASH_UPDATE_CHECK"], "false", StringComparison.OrdinalIgnoreCase),
        CacheDir: Path.GetFullPath(c["GAMESTASH_CACHE_DIR"] ?? "cache"),
        // 0 = as much as the disk allows (keeping 5 % free)
        CacheMaxBytes: (long)(double.TryParse(c["GAMESTASH_CACHE_MAX_GB"], System.Globalization.CultureInfo.InvariantCulture, out var gb) ? gb * 1_000_000_000 : 0),
        CachePort: Int(c["GAMESTASH_CACHE_PORT"], 80),
        HttpsPort: Int(c["GAMESTASH_HTTPS_PORT"], 443),
        UpstreamDns: DnsServers(c["GAMESTASH_UPSTREAM_DNS"]),
        // Gamestash's own DNS server, only while switched on in the web UI; 0 never listens
        DnsPort: Int(c["GAMESTASH_DNS_PORT"], 53));

    private static int Int(string? value, int fallback) => int.TryParse(value, out var v) ? v : fallback;

    public static readonly string[] DefaultDns = ["1.1.1.1", "9.9.9.9"];

    /// <summary>
    /// The DNS servers for the real addresses, as "address" or "address:port". An entry that isn't one (a
    /// typo, a host name) is left out instead of stopping the cache; with none left, the defaults.
    /// </summary>
    internal static string[] DnsServers(string? value)
    {
        var valid = (value ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => System.Net.IPEndPoint.TryParse(s, out _))
            .ToArray();
        return valid.Length > 0 ? valid : DefaultDns;
    }
}
