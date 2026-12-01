namespace Gamestash.Metrics;

/// <summary>
/// GAMESTASH_METRICS=true switches /metrics on (off by default: the numbers say what the home network
/// downloads). GAMESTASH_METRICS_TOKEN, if set, has to come as "Authorization: Bearer …".
/// </summary>
public sealed record MetricsOptions(bool Enabled, string? Token)
{
    public static MetricsOptions From(IConfiguration c) => new(
        c["GAMESTASH_METRICS"]?.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on",
        c["GAMESTASH_METRICS_TOKEN"] is { } t && t.Trim().Length > 0 ? t.Trim() : null);
}
