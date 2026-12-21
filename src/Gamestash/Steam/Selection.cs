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
    /// <param name="licensedApps">apps whose owned packages explicitly define depot lists; null falls back to checking <paramref name="licensed"/> per app/DLC.</param>
    public static IReadOnlyList<SelectedDepot> Select(
        AppInfo app,
        GameSettings s,
        Func<uint, AppInfo?> lookup,
        IReadOnlySet<uint> ownedDlcs,
        IReadOnlySet<uint>? licensed = null,
        IReadOnlySet<uint>? licensedApps = null)
    {
        var result = new List<SelectedDepot>();
        var wantedDlcs = s.Dlcs is null ? ownedDlcs : s.Dlcs.Where(ownedDlcs.Contains).ToHashSet();

        var baseFilterActive = licensed is not null && (licensedApps is not null
            ? licensedApps.Contains(app.AppId)
            : app.Depots.Any(d => !IsSharedInstall(d) && d.DlcAppId is null && licensed.Contains(d.DepotId)));

        var dlcFilterCache = new Dictionary<(uint DlcId, bool Separate), bool>();
        bool IsDlcFilterActive(uint dlcId, IReadOnlyList<DepotInfo> depots, bool separateApp)
        {
            if (licensed is null) return false;
            if (dlcFilterCache.TryGetValue((dlcId, separateApp), out var active)) return active;
            active = licensedApps is not null
                ? licensedApps.Contains(dlcId)
                : depots.Any(x => !IsSharedInstall(x) && (separateApp || x.DlcAppId == dlcId) && licensed.Contains(x.DepotId));
            return dlcFilterCache[(dlcId, separateApp)] = active;
        }

        bool IsLicensed(DepotInfo d, IReadOnlyList<DepotInfo> depots)
        {
            if (licensed is null || IsSharedInstall(d)) return true;
            if (d.DlcAppId is { } dlc)
            {
                if (!IsDlcFilterActive(dlc, depots, false)) return true;
                return licensed.Contains(d.DepotId) || d.DlcAppId == d.DepotId;
            }
            return !baseFilterActive || licensed.Contains(d.DepotId);
        }

        void AddDepot(uint appId, DepotInfo d, uint? dlcId)
        {
            // A game can pin its own version of another app's depot, even on a beta.
            // The manifest request still uses the source app ID.
            var source = d.FromApp ?? appId;
            var shared = IsSharedInstall(d);
            if (!shared && Manifest(d, s.Branch) is { } m)
            {
                result.Add(new SelectedDepot(source, d.DepotId, m, ManifestBranch(d, s.Branch), dlcId, false, d.Language));
                return;
            }
            if (source == appId) return;
            var other = lookup(source)?.Depots.FirstOrDefault(x => x.DepotId == d.DepotId);
            if (other is not null && Manifest(other, "public") is { } fallback)
                result.Add(new SelectedDepot(source, d.DepotId, fallback, "public", dlcId, shared, d.Language));
        }

        var osHas64 = OsWith64(app.Depots, s, wantedDlcs, d => IsLicensed(d, app.Depots), s.Branch);

        foreach (var d in app.Depots)
        {
            if (!Wanted(d, s, osHas64)) continue;
            if (d.DlcAppId is { } dlc && !wantedDlcs.Contains(dlc)) continue;
            if (!IsLicensed(d, app.Depots)) continue;
            AddDepot(app.AppId, d, d.DlcAppId);
        }

        // older games ship DLC in the DLC's own app
        foreach (var dlcId in wantedDlcs)
        {
            if (lookup(dlcId) is not { } dlcApp || dlcApp.AppId == app.AppId) continue;
            bool IsDlcAppDepotLicensed(DepotInfo d)
            {
                if (licensed is null) return true;
                if (!IsDlcFilterActive(dlcApp.AppId, dlcApp.Depots, true)) return true;
                return licensed.Contains(d.DepotId) || d.DepotId == dlcApp.AppId;
            }
            var dlc64 = OsWith64(dlcApp.Depots, s, wantedDlcs, IsDlcAppDepotLicensed, s.Branch);
            foreach (var d in dlcApp.Depots)
            {
                if (IsSharedInstall(d) || !Wanted(d, s, dlc64) || !IsDlcAppDepotLicensed(d) || result.Any(r => r.DepotId == d.DepotId)) continue;
                AddDepot(dlcApp.AppId, d, dlcApp.AppId);
            }
        }
        return result;
    }

    // Only shared installs (e.g. Steamworks redistributables) bypass the game's depot list.
    private static bool IsSharedInstall(DepotInfo d) => d.FromApp is not null && d.SharedInstall;

    private static HashSet<string> OsWith64(IReadOnlyList<DepotInfo> depots, GameSettings s, IReadOnlySet<uint> wantedDlcs, Func<DepotInfo, bool> isLicensed, string branch)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var os in s.Os)
        {
            if (depots.Any(d =>
                    !IsSharedInstall(d)
                    && d.Arch == "64"
                    && (d.Os.Count == 0 || d.Os.Contains(os, StringComparer.OrdinalIgnoreCase))
                    && (d.DlcAppId is not { } dlc || wantedDlcs.Contains(dlc))
                    && isLicensed(d)
                    && MatchesPrefs(d, s)
                    && Manifest(d, branch) is not null))
                set.Add(os);
        }
        return set;
    }

    private static bool Wanted(DepotInfo d, GameSettings s, HashSet<string> osHas64)
    {
        if (!OsMatches(d, s.Os)) return false;
        // a 64-bit OS takes the 64-bit depot when an eligible one exists for that OS
        if (d.Arch == "32")
        {
            var matching = d.Os.Count == 0
                ? s.Os
                : d.Os.Where(o => s.Os.Contains(o, StringComparer.OrdinalIgnoreCase)).ToList();
            if (matching.Count > 0 && matching.All(osHas64.Contains)) return false;
        }
        return MatchesPrefs(d, s);
    }

    private static bool MatchesPrefs(DepotInfo d, GameSettings s)
    {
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
