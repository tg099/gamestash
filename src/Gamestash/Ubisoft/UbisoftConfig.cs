namespace Gamestash.Ubisoft;

/// <summary>
/// What Gamestash reads from a game's configuration (the YAML Ubisoft Connect keeps per product): its
/// name and pictures. Names and file names may be keys into "localizations: default:"; pictures are files
/// on Ubisoft's asset CDN.
/// </summary>
public sealed record UbisoftConfig(string? Name, string? Thumb, string? Background)
{
    public const string AssetBase = "https://ubistatic3-a.akamaihd.net/orbit/uplay_launcher_3_0/assets/";

    public static UbisoftConfig Parse(string? yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml)) return new(null, null, null);
        var root = new Dictionary<string, string>(StringComparer.Ordinal);
        var loc = new Dictionary<string, string>(StringComparer.Ordinal);
        string? section = null;
        string? sub = null;
        foreach (var raw in yaml.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.TrimStart().StartsWith('#') || line.Trim().Length == 0) continue;
            var indent = line.Length - line.TrimStart().Length;
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var key = line[..colon].Trim();
            var value = Unquote(line[(colon + 1)..].Trim());
            if (indent == 0)
            {
                section = key;
                sub = null;
                continue;
            }
            if (section == "root" && indent <= 2 && value.Length > 0) root.TryAdd(key, value);
            else if (section == "localizations")
            {
                if (value.Length == 0) sub = key;
                else if (sub == "default") loc.TryAdd(key, value);
            }
        }
        string? Get(string k) => root.TryGetValue(k, out var v) ? loc.GetValueOrDefault(v, v) : null;
        string? Img(string k) => Get(k) is { Length: > 0 } f && !f.Contains("..") ? (f.StartsWith("https://", StringComparison.Ordinal) ? f : AssetBase + f) : null;
        return new(Get("name"), Img("thumb_image"), Img("background_image"));
    }

    private static string Unquote(string v) =>
        v.Length >= 2 && (v[0] == '"' && v[^1] == '"' || v[0] == '\'' && v[^1] == '\'') ? v[1..^1] : v;
}
