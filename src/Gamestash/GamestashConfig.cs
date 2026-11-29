namespace Gamestash;

/// <summary>Settings from the environment (GAMESTASH_*). The Docker image sets the container defaults.</summary>
public sealed record GamestashConfig(
    string DataDir,
    string WebDir,
    int WebPort,
    string Version,
    string UpdateRepo,
    bool UpdateCheck)
{
    public string Source => $"https://github.com/{UpdateRepo}";

    public static GamestashConfig From(IConfiguration c) => new(
        DataDir: Path.GetFullPath(c["GAMESTASH_DATA_DIR"] ?? "data"),
        WebDir: Path.GetFullPath(c["GAMESTASH_WEB_DIR"] ?? Path.Combine(AppContext.BaseDirectory, "wwwroot")),
        WebPort: int.TryParse(c["GAMESTASH_WEB_PORT"], out var p) ? p : 8080,
        Version: c["GAMESTASH_VERSION"] is { Length: > 0 } v ? v : "dev",
        UpdateRepo: c["GAMESTASH_UPDATE_REPO"] is { Length: > 0 } r ? r : "tg099/gamestash",
        UpdateCheck: !string.Equals(c["GAMESTASH_UPDATE_CHECK"], "false", StringComparison.OrdinalIgnoreCase));
}
