namespace Gamestash.Steam;

/// <summary>How a followed game is kept up to date.</summary>
public static class UpdateModes
{
    public const string Auto = "auto";
    /// <summary>only if someone played it in the last N days</summary>
    public const string Played = "played";
    /// <summary>show the update with its size and wait for a click</summary>
    public const string Ask = "ask";
    public const string Never = "never";

    public static bool Valid(string? m) => m is Auto or Played or Ask or Never;
}

/// <summary>The admin's defaults for every game. Stored as one JSON value.</summary>
public sealed record SteamDefaults
{
    public string UpdateMode { get; init; } = UpdateModes.Auto;
    public int PlayedDays { get; init; } = 30;
    public IReadOnlyList<string> Languages { get; init; } = ["german", "english"];
    public IReadOnlyList<string> Os { get; init; } = ["windows"];
    /// <summary>"gekauft heißt laden": a new purchase is loaded right away</summary>
    public bool LoadPurchases { get; init; }
    /// <summary>a PC loads a game nobody follows: ask whether to keep it updated</summary>
    public bool SuggestFromCache { get; init; } = true;
    /// <summary>followed games that become preloadable are preloaded</summary>
    public bool Preload { get; init; } = true;
    /// <summary>requests from normal users are approved without an admin</summary>
    public bool AutoApprove { get; init; }
    /// <summary>default request quota per user in bytes; 0 = no limit</summary>
    public long DefaultQuota { get; init; }
}

/// <summary>Per-game overrides; null means "as in the defaults".</summary>
public sealed record GameOverride
{
    public string? UpdateMode { get; init; }
    public int? PlayedDays { get; init; }
    public IReadOnlyList<string>? Languages { get; init; }
    public IReadOnlyList<string>? Os { get; init; }
    public string? Branch { get; init; }
    /// <summary>chosen DLCs; null = every DLC somebody owns</summary>
    public IReadOnlyList<uint>? Dlcs { get; init; }
}

public sealed record GameSettings(string UpdateMode, int PlayedDays, IReadOnlyList<string> Languages, IReadOnlyList<string> Os, string Branch, IReadOnlyList<uint>? Dlcs)
{
    public static GameSettings Of(SteamDefaults d, GameOverride? o) => new(
        o?.UpdateMode is { } m && UpdateModes.Valid(m) ? m : d.UpdateMode,
        o?.PlayedDays ?? d.PlayedDays,
        o?.Languages ?? d.Languages,
        o?.Os ?? d.Os,
        string.IsNullOrWhiteSpace(o?.Branch) ? "public" : o!.Branch!,
        o?.Dlcs);
}

/// <summary>A depot picked for download, with the manifest of the chosen branch.</summary>
/// <param name="AppId">the app the manifest belongs to (for shared installs the redistributables app)</param>
public sealed record SelectedDepot(uint AppId, uint DepotId, ManifestRef Manifest, string Branch, uint? DlcAppId, bool Shared, string? Language);

/// <summary>
/// Which depots a Windows PC in this household would download for a game – the same choice Steam makes:
/// the PC's OS and 64-bit, the chosen languages, owned DLC, and the shared redistributables.
/// </summary>
public static class DepotSelector
{
    /// <param name="lookup">other apps' info, for shared installs and DLC that bring their own depots</param>
    /// <param name="ownedDlcs">DLC app ids somebody in the household owns</param>
    /// <param name="licensed">depots the household's licenses grant, or null when unknown. Steam installs only
    /// these: Counter-Strike 2 still lists old CS:GO depots that no license contains, and asking for their
    /// manifests fails.</param>
    public static IReadOnlyList<SelectedDepot> Select(AppInfo app, GameSettings s, Func<uint, AppInfo?> lookup, IReadOnlySet<uint> ownedDlcs, IReadOnlySet<uint>? licensed = null)
    {
        // only trust the license lists when they say something about this game at all
        if (licensed is not null && !app.Depots.Any(d => d.FromApp is null && licensed.Contains(d.DepotId))) licensed = null;
        var result = new List<SelectedDepot>();
        var wantedDlcs = s.Dlcs is null ? ownedDlcs : s.Dlcs.Where(ownedDlcs.Contains).ToHashSet();
        var has64 = app.Depots.Any(d => d.Arch == "64" && OsMatches(d, s.Os));

        foreach (var d in app.Depots)
        {
            if (!Wanted(d, s, has64)) continue;
            if (d.DlcAppId is { } dlc && !wantedDlcs.Contains(dlc)) continue;
            // owning an app also grants the depot with the same id: 3DMark's benchmarks are DLC depots
            // numbered like their DLC app, and the package lists only the apps
            if (licensed is not null && d.FromApp is null && !licensed.Contains(d.DepotId) && d.DlcAppId != d.DepotId) continue;
            if (d.FromApp is { } from && from != app.AppId)
            {
                // Steamworks Common Redistributables & co: the manifest is in the other app's entry
                var other = lookup(from)?.Depots.FirstOrDefault(x => x.DepotId == d.DepotId);
                if (other is not null && Manifest(other, "public") is { } shared)
                    result.Add(new SelectedDepot(from, d.DepotId, shared, "public", null, true, d.Language));
                continue;
            }
            if (Manifest(d, s.Branch) is { } m)
                result.Add(new SelectedDepot(app.AppId, d.DepotId, m, ManifestBranch(d, s.Branch), d.DlcAppId, false, d.Language));
        }

        // older games ship DLC in the DLC's own app
        foreach (var dlcId in wantedDlcs)
        {
            if (lookup(dlcId) is not { } dlcApp || dlcApp.AppId == app.AppId) continue;
            var dlc64 = dlcApp.Depots.Any(d => d.Arch == "64" && OsMatches(d, s.Os));
            foreach (var d in dlcApp.Depots)
            {
                if (d.FromApp is not null || !Wanted(d, s, dlc64) || result.Any(r => r.DepotId == d.DepotId)) continue;
                if (Manifest(d, "public") is { } m)
                    result.Add(new SelectedDepot(dlcApp.AppId, d.DepotId, m, "public", dlcApp.AppId, false, d.Language));
            }
        }
        return result;
    }

    private static bool Wanted(DepotInfo d, GameSettings s, bool has64)
    {
        if (!OsMatches(d, s.Os)) return false;
        // a 64-bit Windows takes the 64-bit depot when there is one
        if (d.Arch == "32" && has64) return false;
        if (d.Language is { Length: > 0 } lang && !s.Languages.Contains(lang, StringComparer.OrdinalIgnoreCase)) return false;
        if (d.LowViolence) return false;
        if (d.Realm is { Length: > 0 } realm && realm != "steamglobal") return false;
        return true;
    }

    private static bool OsMatches(DepotInfo d, IReadOnlyList<string> os) => d.Os.Count == 0 || d.Os.Any(o => os.Contains(o, StringComparer.OrdinalIgnoreCase));

    /// <summary>The branch's manifest; depots a beta doesn't change come from public, as in Steam.</summary>
    public static ManifestRef? Manifest(DepotInfo d, string branch)
    {
        if (d.Manifests.TryGetValue(branch, out var m) && m.Gid != 0) return m;
        if (branch != "public" && d.Manifests.TryGetValue("public", out var p) && p.Gid != 0) return p;
        return null;
    }

    private static string ManifestBranch(DepotInfo d, string branch) =>
        d.Manifests.TryGetValue(branch, out var m) && m.Gid != 0 ? branch : "public";

    /// <summary>The languages a game offers as depots (for the settings sheet).</summary>
    public static IReadOnlyList<string> DepotLanguages(AppInfo app) =>
        app.Depots.Select(d => d.Language).OfType<string>().Where(l => l.Length > 0).Distinct().Order().ToList();
}
