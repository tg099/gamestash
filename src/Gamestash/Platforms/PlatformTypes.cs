using System.Text.Json.Serialization;
using Gamestash.Prefill;

namespace Gamestash.Platforms;

// Epic and Battle.net work the same way from Gamestash's side: a list of games with a current version,
// and for each version the files a PC downloads. Everything around that (library, checking against the
// cache, preview, loading, keeping up to date, update modes) is shared and lives in this folder; each
// platform only answers the questions in IGamePlatform.

/// <summary>A game as a platform lists it right now.</summary>
/// <param name="Id">the platform's id (Epic app name, Battle.net product code)</param>
/// <param name="Version">changes with every new build; compared to spot updates</param>
/// <param name="Owners">who in the household has it (display names)</param>
/// <param name="LastPlayed">unix seconds, if the platform knows</param>
public sealed record PlatformTitle(string Id, string Name, string? Image, string? ImageWide, string Version, IReadOnlyList<string> Owners, long? LastPlayed);

/// <summary>Something to choose per game: an Epic install tag, a Battle.net language.</summary>
public sealed record PlanOption(string Id, string Label, long Size, bool Default);

/// <summary>A part of a game shown in its sheet (base game, DLC, language).</summary>
public sealed record PlanPart(string Name, long Size);

/// <summary>
/// What a PC downloads for the current version with these choices. If <paramref name="Complete"/> is
/// false, <paramref name="Items"/> are files needed first to work out the rest (Battle.net's archive
/// indexes): they are loaded, then the plan is made again.
/// </summary>
/// <param name="Groups">the cache groups the files fall into (for lookups and for the storage view)</param>
public sealed record PlatformPlan(string Version, bool Complete, IReadOnlyList<PrefillItem> Items, IReadOnlyList<string> Groups,
    IReadOnlyList<PlanOption> Options, IReadOnlyList<PlanPart> Parts, long Size)
{
    public long Download => Items.Sum(i => i.Size);
}

/// <summary>What the sheet shows of a game's last plan: its options and parts, for that version.</summary>
public sealed record PlanInfo(string Version, IReadOnlyList<PlanOption> Options, IReadOnlyList<PlanPart> Parts);

/// <summary>
/// Language codes as the platforms write them: Battle.net "deDE", Riot "de_DE", Ubisoft "de-DE". A choice
/// saved in one form matches the others, so defaults and overrides survive the platform's spelling.
/// </summary>
public static class LanguageCodes
{
    /// <summary>The languages most games have, as BCP 47 tags; offered until a game's own list is known.</summary>
    public static readonly string[] Common = ["de-DE", "en-US", "en-GB", "fr-FR", "es-ES", "es-MX", "it-IT", "pl-PL", "ru-RU", "pt-BR", "ja-JP", "ko-KR", "zh-TW", "zh-CN"];

    public static string Normalize(string code) => code.Replace("_", "").Replace("-", "").ToLowerInvariant();

    /// <summary>The language part of a code: "de" of "de_DE", "deDE", "de-DE" and "de".</summary>
    public static string PrimaryOf(string code)
    {
        var sep = code.IndexOfAny(['-', '_']);
        if (sep > 0) return code[..sep].ToLowerInvariant();
        // Battle.net's "deDE": the language, then the region in capitals
        return code.Length == 4 && char.IsLower(code[0]) && char.IsUpper(code[2]) ? code[..2] : code.ToLowerInvariant();
    }

    /// <summary>The same language; a code without a region ("de") matches every region of its language.</summary>
    public static bool Same(string a, string b) =>
        Normalize(a) == Normalize(b) || (PrimaryOf(a) == Normalize(a) || PrimaryOf(b) == Normalize(b)) && PrimaryOf(a) == PrimaryOf(b);

    /// <summary>The platform's own spelling of each chosen code it has (the exact one first); others are dropped.</summary>
    public static List<string> Pick(IEnumerable<string> chosen, IEnumerable<string> available)
    {
        var list = available.ToList();
        var byNorm = list.GroupBy(Normalize).ToDictionary(g => g.Key, g => g.First());
        return chosen.SelectMany(c => byNorm.TryGetValue(Normalize(c), out var exact) ? [exact] : list.Where(a => Same(c, a)))
            .Distinct().ToList();
    }
}

/// <summary>The questions each platform answers.</summary>
public interface IGamePlatform
{
    /// <summary>The cache's platform key, also the first part of the cache key ("epicgames", "blizzard").</summary>
    string Service { get; }

    /// <summary>Headers a PC sends with its downloads.</summary>
    IReadOnlyList<KeyValuePair<string, string>> Headers { get; }

    /// <summary>All games known now. Throws if the platform can't be reached.</summary>
    Task<IReadOnlyList<PlatformTitle>> TitlesAsync(CancellationToken ct);

    /// <param name="choices">chosen option ids; null for the platform's default</param>
    Task<PlatformPlan> PlanAsync(PlatformTitle title, IReadOnlyList<string>? choices, CancellationToken ct);

    /// <summary>
    /// Several games' files can lie in one cache group (Battle.net: WoW and WoW Classic share /tpr/wow).
    /// Tidying up then only removes files earlier versions of the same game had.
    /// </summary>
    bool SharedGroups => false;

    /// <summary>
    /// The languages a game has as far as known without its file list (Riot's configuration names them),
    /// so they can be chosen before the size was ever worked out; null: none known yet.
    /// </summary>
    IReadOnlyList<string>? LanguagesOf(PlatformTitle title) => null;

    /// <summary>
    /// Cache groups this game's files fall into when known cheaply without reading the full file list
    /// (used for tidying shared groups). Null if unknown without a full plan.
    /// </summary>
    Task<IReadOnlyList<string>?> GroupsOfAsync(PlatformTitle title, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>?>(null);
}

/// <summary>The admin's defaults for one platform's games.</summary>
public sealed record PlatformDefaults
{
    public string UpdateMode { get; init; } = "auto";
    public int PlayedDays { get; init; } = 30;
    /// <summary>Default choices (Battle.net: languages); null: the platform decides</summary>
    public IReadOnlyList<string>? Choices { get; init; }
}

/// <summary>A game's own settings; null fields follow the defaults.</summary>
public sealed record PlatformOverride
{
    public string? UpdateMode { get; init; }
    public int? PlayedDays { get; init; }
    public IReadOnlyList<string>? Choices { get; init; }
}

public sealed record PlatformSettings(string UpdateMode, int PlayedDays, IReadOnlyList<string>? Choices)
{
    public static PlatformSettings Of(PlatformDefaults d, PlatformOverride? o) => new(
        o?.UpdateMode is { } m && Steam.UpdateModes.Valid(m) ? m : d.UpdateMode,
        o?.PlayedDays ?? d.PlayedDays,
        o?.Choices ?? d.Choices);
}

/// <summary>How much of a game's version is in the cache.</summary>
public sealed record PlatformState(string Version, long Total, long Cached, bool Exact, long CheckedAt)
{
    [JsonIgnore] public long Missing => Math.Max(0, Total - Cached);
    [JsonIgnore] public bool Complete => Total > 0 && Cached >= Total;
}

/// <summary>An update waiting for the admin (update mode "ask").</summary>
public sealed record PlatformPending(string Version, long Bytes, long DetectedAt);

/// <summary>What loading would mean right now.</summary>
public sealed record PlatformPreview(long Download, long Total, long Cached, int MissingFiles, long? Finish, long FreeAfter, bool Exact, bool Staged);

/// <summary>One stored game row.</summary>
public sealed class PlatformGameRow
{
    public string Service { get; set; } = "";
    public string GameId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Image { get; set; }
    public string? ImageWide { get; set; }
    public string? Version { get; set; }
    public string? Owners { get; set; }
    public bool Follow { get; set; }
    public string? Settings { get; set; }
    public string Mark { get; set; } = "";
    public string? Loaded { get; set; }
    public string? Pending { get; set; }
    public string? Checked { get; set; }
    public string? Groups { get; set; }
    public string? PlanInfo { get; set; }
    public long? StageJob { get; set; }
    public long? LastJob { get; set; }
    public long? LastJobAt { get; set; }
    public long? LastPlayed { get; set; }
    public long SeenAt { get; set; }
    public bool Gone { get; set; }
}
