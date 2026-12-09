using System.Text.Json;
using System.Text.RegularExpressions;
using Gamestash.Platforms;
using Gamestash.Proxy;

namespace Gamestash.Epic;

/// <summary>
/// One choice of a game's selective download: a language or optional content, and the install tags of its files.
/// <paramref name="Language"/>: a BCP 47 tag ("de", "es-MX") if the entry is a language.
/// </summary>
public sealed record SdlEntry(string Key, string Name, IReadOnlyList<string> Tags, string? Language)
{
    /// <summary>The option id: the language for languages (so defaults like "de-DE" match), else the key.</summary>
    public string Id => Language ?? Key;
}

/// <summary>
/// What Epic's install tags mean per game ("voice_de_de" is German). Epic's launcher knows it per game but
/// doesn't publish it; legendary keeps the definitions at api.legendary.gl. Gamestash fetches the whole
/// list (index plus every game in it, a few KB, never only the games of a library) once a week and keeps
/// it in the data folder.
/// </summary>
public sealed partial class EpicSdl(GamestashConfig config, IHttpClientFactory http, ILogger<EpicSdl> log)
{
    public const string Required = "__required";
    private const string Api = "https://api.legendary.gl/v1/";
    private static readonly TimeSpan Every = TimeSpan.FromDays(7);
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private Stored? _stored;

    private sealed record Stored(DateTimeOffset At, Dictionary<string, int> Versions, Dictionary<string, List<SdlEntry>> Games);

    private string File => Path.Combine(config.DataDir, "epic-sdl.json");

    [GeneratedRegex("^([a-z]{2,3})(?:-([a-z]{2}|[a-z]{4}))?$", RegexOptions.CultureInvariant)]
    private static partial Regex LanguageKey();

    private Stored Load()
    {
        if (_stored is { } s) return s;
        try
        {
            if (System.IO.File.Exists(File))
                return _stored = JsonSerializer.Deserialize<Stored>(System.IO.File.ReadAllText(File)) ?? Empty();
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            log.LogDebug("Epic download definitions not read: {Message}", e.Message);
        }
        return _stored = Empty();
    }

    private static Stored Empty() => new(DateTimeOffset.MinValue, [], []);

    /// <summary>The definitions for an app ("Fortnite", or a hex app name), or null if there are none.</summary>
    public IReadOnlyList<SdlEntry>? For(string appName)
    {
        var games = Load().Games;
        if (games.TryGetValue(appName, out var exact)) return exact;
        // as legendary: a definition named after the start of the app name ("Fortnite" for "FortniteClient")
        var prefix = games.Keys.Where(k => appName.StartsWith(k, StringComparison.Ordinal)).OrderByDescending(k => k.Length).FirstOrDefault();
        return prefix is null ? null : games[prefix];
    }

    /// <summary>Fetches the list again if it's older than a week. Keeps the old one if legendary can't be reached.</summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - Load().At < Every) return;
        await _refresh.WaitAsync(ct);
        try
        {
            var old = Load();
            if (DateTimeOffset.UtcNow - old.At < Every) return;
            var client = http.CreateClient(PlatformHttp.Name);
            using var index = JsonDocument.Parse(await client.GetStringAsync(Api + "version.json", ct));
            var versions = new Dictionary<string, int>(StringComparer.Ordinal);
            if (index.RootElement.TryGetProperty("game_overrides", out var go) && go.TryGetProperty("sdl_config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
                foreach (var p in cfg.EnumerateObject())
                    // the Unreal Engine and Mac builds aren't games a PC here installs
                    if (!p.Name.StartsWith("UE_", StringComparison.Ordinal) && !p.Name.EndsWith("_Mac", StringComparison.Ordinal) && p.Value.TryGetInt32(out var v))
                        versions[p.Name] = v;
            var games = new Dictionary<string, List<SdlEntry>>(StringComparer.Ordinal);
            foreach (var (app, version) in versions)
            {
                if (old.Versions.GetValueOrDefault(app) == version && old.Games.TryGetValue(app, out var same))
                {
                    games[app] = same;
                    continue;
                }
                try
                {
                    using var doc = JsonDocument.Parse(await client.GetStringAsync($"{Api}sdl/{Uri.EscapeDataString(app)}.json", ct));
                    games[app] = Parse(doc.RootElement);
                }
                catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or UpstreamException && !ct.IsCancellationRequested)
                {
                    log.LogDebug("Epic download definition of {App} not read: {Message}", app, e.Message);
                    if (old.Games.TryGetValue(app, out var keep)) games[app] = keep;
                }
            }
            var fresh = new Stored(DateTimeOffset.UtcNow, versions, games);
            _stored = fresh;
            var tmp = File + ".tmp";
            await System.IO.File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(fresh), ct);
            System.IO.File.Move(tmp, File, overwrite: true);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or IOException or TaskCanceledException or UpstreamException && !ct.IsCancellationRequested)
        {
            log.LogInformation("Epic download definitions not refreshed: {Message}", e.Message);
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <summary>A game's definition: { "de": { "name": "Deutsch", "tags": ["voice_de_de"] }, "__required": { … } }.</summary>
    internal static List<SdlEntry> Parse(JsonElement root)
    {
        var list = new List<SdlEntry>();
        if (root.ValueKind != JsonValueKind.Object) return list;
        foreach (var p in root.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.Object) continue;
            var tags = p.Value.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array
                ? t.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                : [];
            var name = p.Value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : p.Name;
            list.Add(new SdlEntry(p.Name, Clean(name), tags, p.Name == Required ? null : LanguageOf(p.Name)));
        }
        return list;
    }

    /// <summary>"(Language Pack) Deutsch" → "Deutsch".</summary>
    private static string Clean(string name) => Regex.Replace(name, @"^\((Language Pack|Additional Languages)\)\s*", "", RegexOptions.IgnoreCase);

    /// <summary>A definition key as a language: "de" → "de", "es_mx" → "es-MX", "zh-Hans" → "zh-CN"; null if it isn't one ("hd_textures").</summary>
    internal static string? LanguageOf(string key)
    {
        var k = key.Replace('_', '-').ToLowerInvariant();
        // keys the definitions use for languages that aren't ISO codes
        k = k switch
        {
            "cr" => "cs",
            "cn" => "zh-cn",
            "zh-hans" => "zh-cn",
            "zh-hant" => "zh-tw",
            _ => k,
        };
        var m = LanguageKey().Match(k);
        if (!m.Success) return null;
        var lang = m.Groups[1].Value;
        // a three-letter key is a word ("stw"), not a language
        if (lang.Length == 3) return null;
        return m.Groups[2].Success ? $"{lang}-{m.Groups[2].Value.ToUpperInvariant()}" : lang;
    }
}
