using Gamestash.Games;

namespace Gamestash.Steam;

/// <summary>Who in the household has a game: the linked account, its Gamestash user, and whether it came via Steam Family.</summary>
public sealed record Owner(long AccountId, long UserId, string Name, bool Family);

/// <summary>
/// The merged library of all linked accounts, in memory: rebuilt from the tables after every sync, read
/// by the UI, the update watcher and the cache view (<see cref="IGameCatalog"/>).
/// </summary>
public sealed class SteamLibrary(SteamStore store) : IGameCatalogSource
{
    public sealed class Snapshot
    {
        public static readonly Snapshot Empty = new();

        public Dictionary<uint, AppInfo> Apps { get; init; } = [];
        public Dictionary<uint, List<Owner>> Owners { get; init; } = [];
        /// <summary>depot → game (DLC depots count for their game)</summary>
        public Dictionary<uint, uint> DepotGame { get; init; } = [];
        /// <summary>depot → owning app id (for shared depots and separate-app DLCs, used by GetCDNAuthToken)</summary>
        public Dictionary<uint, uint> DepotOwner { get; init; } = [];
        public Dictionary<uint, List<uint>> GameDepots { get; init; } = [];
        public IReadOnlyList<uint> Games { get; init; } = [];
        /// <summary>every depot some license in the household grants</summary>
        public HashSet<uint> LicensedDepots { get; init; } = [];
        /// <summary>apps whose owned packages explicitly specify depot lists</summary>
        public HashSet<uint> AppsWithLicensedDepots { get; init; } = [];

        public AppInfo? App(uint id) => Apps.GetValueOrDefault(id);
        public IReadOnlyList<Owner> OwnersOf(uint id) => Owners.TryGetValue(id, out var o) ? o : [];
        public uint OwnerAppOf(uint depotId, uint fallbackAppId) =>
            DepotOwner.TryGetValue(depotId, out var owner) ? owner : DepotGame.GetValueOrDefault(depotId, fallbackAppId);

        /// <summary>DLC of a game that somebody in the household owns.</summary>
        public IReadOnlySet<uint> OwnedDlcs(AppInfo game)
        {
            var set = new HashSet<uint>();
            foreach (var d in game.Dlcs) if (Owners.ContainsKey(d)) set.Add(d);
            foreach (var d in game.Depots) if (d.DlcAppId is { } dlc && Owners.ContainsKey(dlc)) set.Add(dlc);
            foreach (var (id, a) in Apps) if (a.ParentId == game.AppId && a.IsDlc && Owners.ContainsKey(id)) set.Add(id);
            return set;
        }
    }

    private volatile Snapshot _snap = Snapshot.Empty;
    private int _loaded;

    public Snapshot Current
    {
        get
        {
            if (Interlocked.CompareExchange(ref _loaded, 1, 0) == 0) Rebuild();
            return _snap;
        }
    }

    public event Action? Changed;

    public void Rebuild()
    {
        Interlocked.Exchange(ref _loaded, 1);
        _snap = Build(store.Apps(), store.Packages(), store.Licenses(), store.Accounts());
        Changed?.Invoke();
    }

    /// <summary>For tests: a snapshot without the database.</summary>
    internal void Use(Snapshot s)
    {
        Interlocked.Exchange(ref _loaded, 1);
        _snap = s;
    }

    public static Snapshot Build(
        IReadOnlyList<AppInfo> apps,
        IReadOnlyList<PackageInfo> packages,
        IReadOnlyList<(long AccountId, uint PackageId, uint Owner)> licenses,
        IReadOnlyList<SteamAccount> accounts)
    {
        var appMap = apps.ToDictionary(a => a.AppId);
        var pkgMap = packages.ToDictionary(p => p.PackageId);
        var accMap = accounts.ToDictionary(a => a.Id);

        var owners = new Dictionary<uint, List<Owner>>();
        var licensedDepots = new HashSet<uint>();
        var explicitApps = new HashSet<uint>();
        var wildcardApps = new HashSet<uint>();
        foreach (var (accountId, packageId, ownerId) in licenses)
        {
            if (!pkgMap.TryGetValue(packageId, out var pkg) || !accMap.TryGetValue(accountId, out var acc)) continue;
            if (pkg.DepotIds.Count > 0)
            {
                licensedDepots.UnionWith(pkg.DepotIds);
                foreach (var appId in pkg.AppIds) explicitApps.Add(appId);
            }
            else
            {
                foreach (var appId in pkg.AppIds) wildcardApps.Add(appId);
            }
            // a license that belongs to another family member's account
            var family = ownerId != 0 && ownerId != acc.AccountId;
            foreach (var appId in pkg.AppIds)
            {
                if (!owners.TryGetValue(appId, out var list)) owners[appId] = list = [];
                var existing = list.FindIndex(o => o.AccountId == accountId);
                if (existing < 0) list.Add(new Owner(accountId, acc.UserId, acc.PersonaName ?? acc.AccountName, family));
                // own purchase wins over a shared one
                else if (list[existing].Family && !family) list[existing] = list[existing] with { Family = false };
            }
        }
        explicitApps.ExceptWith(wildcardApps);

        var depotGame = new Dictionary<uint, uint>();
        var depotOwner = new Dictionary<uint, uint>();
        var gameDepots = new Dictionary<uint, List<uint>>();
        // games first, so a depot listed by both a game and its DLC app is the game's
        foreach (var a in apps.OrderBy(a => a.IsGame ? 0 : 1))
        {
            var game = a.IsDlc && a.ParentId is { } p && appMap.ContainsKey(p) ? p : a.AppId;
            foreach (var d in a.Depots)
            {
                if (d.FromApp is { } from && from != a.AppId) continue;
                depotOwner.TryAdd(d.DepotId, a.AppId);
                if (depotGame.TryAdd(d.DepotId, game))
                {
                    if (!gameDepots.TryGetValue(game, out var list)) gameDepots[game] = list = [];
                    list.Add(d.DepotId);
                }
            }
        }
        // if an owning app (e.g. shared redist) wasn't synced into apps yet, still retain its FromApp id
        foreach (var a in apps)
            foreach (var d in a.Depots)
                if (d.FromApp is { } from && from != a.AppId)
                    depotOwner.TryAdd(d.DepotId, from);

        var games = owners.Keys.Where(id => appMap.TryGetValue(id, out var a) && a.IsGame).OrderBy(id => appMap[id].Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new Snapshot { Apps = appMap, Owners = owners, DepotGame = depotGame, DepotOwner = depotOwner, GameDepots = gameDepots, Games = games, LicensedDepots = licensedDepots, AppsWithLicensedDepots = explicitApps };
    }

    // ------------------------------------------------------------------ IGameCatalog
    public string Service => "steam";

    public GameInfo? ForGroup(string service, string group)
    {
        if (service != "steam" || !uint.TryParse(group, out var depot)) return null;
        var s = Current;
        if (!s.DepotGame.TryGetValue(depot, out var appId) || s.App(appId) is not { } app) return null;
        return new GameInfo("steam", appId.ToString(), app.Name, app.HeaderImage);
    }

    public IReadOnlyList<string> GroupsOf(string service, string gameId)
    {
        if (service != "steam" || !uint.TryParse(gameId, out var appId)) return [];
        return Current.GameDepots.TryGetValue(appId, out var depots) ? depots.Select(d => d.ToString()).ToList() : [];
    }
}
