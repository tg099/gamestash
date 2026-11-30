using SteamKit2;

namespace Gamestash.Steam;

/// <summary>One manifest of a depot in a branch: what PICS says about the current version.</summary>
/// <param name="Size">bytes on disk once installed</param>
/// <param name="Download">bytes over the internet (compressed chunks)</param>
public sealed record ManifestRef(ulong Gid, long Size, long Download);

/// <summary>A depot as listed in an app's PICS "depots" section.</summary>
/// <param name="Os">"windows", "macos", "linux"; empty = every OS</param>
/// <param name="Arch">"32", "64" or null</param>
/// <param name="Language">Steam language name ("german"); null = all languages</param>
/// <param name="DlcAppId">only for owners of that DLC</param>
/// <param name="FromApp">shared install: the manifest lives in that app (Steamworks Common Redistributables)</param>
public sealed record DepotInfo(
    uint DepotId,
    string? Name,
    IReadOnlyList<string> Os,
    string? Arch,
    string? Language,
    bool LowViolence,
    string? Realm,
    uint? DlcAppId,
    uint? FromApp,
    bool SharedInstall,
    IReadOnlyDictionary<string, ManifestRef> Manifests);

public sealed record BranchInfo(string Name, uint BuildId, string? Description, bool PasswordRequired, long? TimeUpdated);

/// <summary>What Gamestash keeps of an app's product info: enough to pick depots and show the game.</summary>
public sealed record AppInfo(
    uint AppId,
    uint ChangeNumber,
    string Name,
    string Type,
    uint? ParentId,
    string? ReleaseState,
    string? HeaderImage,
    string? Capsule,
    IReadOnlyList<string> Languages,
    IReadOnlyList<DepotInfo> Depots,
    IReadOnlyList<BranchInfo> Branches,
    IReadOnlyList<uint> Dlcs,
    long? ReleaseDate)
{
    /// <summary>
    /// Shown as a game in Gamestash: Steam's "game" and "application" (software such as 3DMark or
    /// Wallpaper Engine is installed the same way). Tools, demos, DLC and configs are not.
    /// </summary>
    public bool IsGame => Type.Equals("game", StringComparison.OrdinalIgnoreCase) || Type.Equals("application", StringComparison.OrdinalIgnoreCase);
    public bool IsDlc => Type.Equals("dlc", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Released later, but the content is already there: Steam lets owners preload (encrypted, the key
    /// comes at launch). PICS marks this with releasestate "preloadonly"; "prerelease" with public
    /// manifests is treated the same.
    /// </summary>
    public bool Preloadable => ReleaseState is "preloadonly" or "prerelease"
        && Depots.Any(d => d.Manifests.TryGetValue("public", out var m) && m.Gid != 0 && m.Download > 0);
}

/// <summary>A package (what a license grants): its apps and depots.</summary>
public sealed record PackageInfo(uint PackageId, uint ChangeNumber, IReadOnlyList<uint> AppIds, IReadOnlyList<uint> DepotIds);

/// <summary>Reads PICS product info (KeyValues) into Gamestash's records. Pure, so tests use recorded data.</summary>
public static class Pics
{
    public const string ImageBase = "https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps";

    public static AppInfo ParseApp(uint appId, uint changeNumber, KeyValue kv)
    {
        var common = kv["common"];
        var depotsKv = kv["depots"];
        var depots = new List<DepotInfo>();
        var branches = new List<BranchInfo>();
        foreach (var child in depotsKv.Children)
        {
            if (child.Name == "branches")
            {
                foreach (var b in child.Children)
                    branches.Add(new BranchInfo(
                        b.Name!,
                        b["buildid"].AsUnsignedInteger(),
                        Str(b["description"])?.Trim(),
                        b["pwdrequired"].AsBoolean(),
                        b["timeupdated"].Value is null ? null : b["timeupdated"].AsLong()));
                continue;
            }
            if (!uint.TryParse(child.Name, out var depotId)) continue;
            depots.Add(ParseDepot(depotId, child));
        }

        var dlcs = new List<uint>();
        foreach (var part in (Str(kv["extended"]["listofdlc"]) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (uint.TryParse(part, out var dlc)) dlcs.Add(dlc);

        var languages = common["languages"].Children.Where(l => l.AsBoolean()).Select(l => l.Name!.ToLowerInvariant()).ToList();
        uint? parent = common["parent"].AsUnsignedInteger() is var p and > 0 ? p : null;
        long? release = common["steam_release_date"].AsLong() is var r and > 0 ? r : null;

        return new AppInfo(
            appId,
            changeNumber,
            Str(common["name"]) ?? $"App {appId}",
            (Str(common["type"]) ?? "unknown").ToLowerInvariant(),
            parent,
            Str(common["releasestate"])?.ToLowerInvariant(),
            Image(appId, Str(common["header_image"]["english"]) ?? "header.jpg"),
            Image(appId, Str(common["library_assets_full"]["library_capsule"]["image"]["english"])),
            languages,
            depots,
            branches,
            dlcs,
            release);
    }

    private static DepotInfo ParseDepot(uint depotId, KeyValue d)
    {
        var config = d["config"];
        var manifests = new Dictionary<string, ManifestRef>(StringComparer.Ordinal);
        foreach (var m in d["manifests"].Children)
        {
            // current format: { gid, size, download }; older data had the gid as the value
            if (m.Children.Count > 0)
                manifests[m.Name!] = new ManifestRef(m["gid"].AsUnsignedLong(), m["size"].AsLong(), m["download"].AsLong());
            else if (ulong.TryParse(m.Value, out var gid))
                manifests[m.Name!] = new ManifestRef(gid, d["maxsize"].AsLong(), 0);
        }
        var os = (Str(config["oslist"]) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(o => o.ToLowerInvariant()).ToList();
        uint? dlc = d["dlcappid"].AsUnsignedInteger() is var x and > 0 ? x : null;
        uint? from = d["depotfromapp"].AsUnsignedInteger() is var f and > 0 ? f : null;
        return new DepotInfo(
            depotId,
            Str(d["name"]),
            os,
            Str(config["osarch"]),
            Str(config["language"])?.ToLowerInvariant(),
            config["lowviolence"].AsBoolean(),
            Str(config["realm"])?.ToLowerInvariant(),
            dlc,
            from,
            d["sharedinstall"].AsBoolean(),
            manifests);
    }

    public static PackageInfo ParsePackage(uint packageId, uint changeNumber, KeyValue kv)
    {
        // product info for a package comes wrapped in a node named after the id
        var root = kv["appids"] == KeyValue.Invalid && kv.Children.Count == 1 ? kv.Children[0] : kv;
        static List<uint> Ids(KeyValue list) => list.Children.Select(c => c.AsUnsignedInteger()).Where(v => v > 0).Distinct().ToList();
        return new PackageInfo(packageId, changeNumber, Ids(root["appids"]), Ids(root["depotids"]));
    }

    /// <summary>
    /// Store images: newer apps name a file with a content hash ("abc…/header.jpg"), older ones just
    /// "header.jpg"; both live under the app's folder on Steam's image CDN.
    /// </summary>
    public static string? Image(uint appId, string? file) =>
        string.IsNullOrWhiteSpace(file) ? null : $"{ImageBase}/{appId}/{file}";

    private static string? Str(KeyValue kv) => string.IsNullOrEmpty(kv.Value) ? null : kv.Value;
}
