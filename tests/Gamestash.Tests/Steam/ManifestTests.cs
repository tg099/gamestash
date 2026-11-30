using Gamestash.Steam;
using SteamKit2;

namespace Gamestash.Tests.Steam;

public sealed class ManifestTests
{
    private static ManifestChunks Real() =>
        SteamKitSession.ChunksOf(DepotManifest.LoadFromFile(Fixtures.PathOf("manifest_1004_7604377918839582995.bin"))!);

    [Fact]
    public void A_real_manifest_as_chunk_list()
    {
        var m = Real();
        Assert.Equal(1004u, m.DepotId);
        Assert.Equal(7604377918839582995ul, m.ManifestId);
        Assert.NotEmpty(m.Chunks);
        // what PICS says about this manifest: 24 251 776 bytes to download, 67 863 136 installed
        Assert.Equal(24251776, m.Download);
        Assert.Equal(67863136, m.Size);
        Assert.Contains(m.Chunks, c => c.Sha == "0af9c131900cb106e2e395f555212f5e019885cc" && c.Compressed == 230832);
        Assert.All(m.Chunks, c => Assert.Matches("^[0-9a-f]{40}$", c.Sha));
    }

    [Fact]
    public void Chunk_lists_survive_the_round_trip()
    {
        var m = Real();
        var back = ManifestStore.Read(ManifestStore.Write(m));
        Assert.Equal(m.DepotId, back.DepotId);
        Assert.Equal(m.ManifestId, back.ManifestId);
        Assert.Equal(m.Chunks, back.Chunks);
        Assert.Throws<InvalidDataException>(() => ManifestStore.Read(ManifestStore.Write(m)[..^3]));
    }

    [Fact]
    public void Diff_against_the_cache()
    {
        var m = Real();
        var cached = m.Chunks.Take(3).Select(c => c.Sha).ToHashSet();
        var (state, missing) = CacheCheck.Diff("1004:7604377918839582995", [m], depot => depot == 1004 ? cached : new HashSet<string>(), 100);
        Assert.True(state.Exact);
        Assert.Equal(m.Download, state.Total);
        Assert.Equal(m.Chunks.Take(3).Sum(c => (long)c.Compressed), state.Cached);
        Assert.Equal(m.Chunks.Count - 3, missing.Count);
        Assert.Equal($"/depot/1004/chunk/{m.Chunks[3].Sha}", missing[0].Path);
        Assert.False(state.Complete);

        var (full, none) = CacheCheck.Diff("v", [m], _ => m.Chunks.Select(c => c.Sha).ToHashSet(), 100);
        Assert.True(full.Complete);
        Assert.Empty(none);
    }

    [Fact]
    public void Estimate_without_manifests()
    {
        var sel = new[]
        {
            new SelectedDepot(1, 11, new ManifestRef(1, 100, 50), "public", null, false, null),
            new SelectedDepot(1, 12, new ManifestRef(2, 100, 30), "public", null, false, null),
        };
        // old versions in the cache can't count for more than the current download
        var s = CacheCheck.Estimate(CacheCheck.VersionOf(sel), sel, new Dictionary<uint, long> { [11] = 80, [12] = 10 }, 5);
        Assert.Equal(80, s.Total);
        Assert.Equal(60, s.Cached);
        Assert.False(s.Exact);
        Assert.Equal("11:1,12:2", s.Version);
    }

    [Fact]
    public void Shared_redistributables_alone_dont_make_a_game_cached()
    {
        var sel = new[]
        {
            new SelectedDepot(1, 11, new ManifestRef(1, 1000, 900), "public", null, false, null),
            new SelectedDepot(228980, 228988, new ManifestRef(2, 100, 10), "public", null, true, null),
        };
        // another game's DirectX is in the cache, nothing of this one: not "1 %"
        var none = CacheCheck.Estimate(CacheCheck.VersionOf(sel), sel, new Dictionary<uint, long> { [228988] = 10 }, 5);
        Assert.Equal(0, none.Cached);
        // once the game itself is there, the redistributables count too
        var some = CacheCheck.Estimate(CacheCheck.VersionOf(sel), sel, new Dictionary<uint, long> { [11] = 300, [228988] = 10 }, 5);
        Assert.Equal(310, some.Cached);

        var own = new ManifestChunks(11, 1, [new ChunkRef(new string('a', 40), 500, 600), new ChunkRef(new string('b', 40), 400, 500)]);
        var redist = new ManifestChunks(228988, 2, [new ChunkRef(new string('c', 40), 10, 20)]);
        var shared = new HashSet<uint> { 228988 };
        var (exactNone, missing) = CacheCheck.Diff("v", [own, redist], d => d == 228988 ? new HashSet<string> { new('c', 40) } : new HashSet<string>(), 5, shared);
        Assert.Equal(0, exactNone.Cached);
        Assert.Equal(0, exactNone.CachedChunks);
        Assert.Equal(2, missing.Count); // the redistributable isn't loaded again
        var (exactSome, _) = CacheCheck.Diff("v", [own, redist], d => d == 228988 ? new HashSet<string> { new('c', 40) } : new HashSet<string> { new('a', 40) }, 5, shared);
        Assert.Equal(510, exactSome.Cached);
    }
}

public sealed class LibraryTests
{
    private static SteamAccount Acc(long id, long user, uint accountId, string name) =>
        new() { Id = id, UserId = user, SteamId = 76561197960265728L + accountId, AccountName = name, PersonaName = name };

    private static DepotInfo Depot(uint id, uint? dlc = null) =>
        new(id, null, ["windows"], null, null, false, null, dlc, null, false,
            new Dictionary<string, ManifestRef> { ["public"] = new(id * 10UL, 1000, 500) });

    [Fact]
    public void Applications_count_as_games_and_dlc_depots_are_licensed_by_their_app()
    {
        // like 3DMark (223850): type "application"; the package lists the benchmark DLC apps and only the
        // main depots, the benchmark depots carry the DLC's app id
        var mark = new AppInfo(223850, 1, "3DMark", "application", null, null, null, null, [],
            [Depot(223851), Depot(402290, 402290), Depot(428810, 428810), Depot(223857)], [], [402290, 428810], null);
        var fireStrike = new AppInfo(402290, 1, "3DMark Fire Strike benchmark", "dlc", 223850, null, null, null, [], [], [], [], null);
        var tool = new AppInfo(1007, 1, "Some SDK", "tool", null, null, null, null, [], [Depot(1008)], [], [], null);
        var packages = new List<PackageInfo> { new(754127, 1, [223850, 402290, 1007], [223851, 1008]) };
        var snap = SteamLibrary.Build([mark, fireStrike, tool], packages, [(1, 754127, 1001)], [Acc(1, 10, 1001, "tristan")]);

        Assert.Equal([223850u], snap.Games);
        var picked = DepotSelector.Select(mark, GameSettings.Of(new SteamDefaults(), null), snap.App, snap.OwnedDlcs(mark), snap.LicensedDepots)
            .Select(d => d.DepotId).ToList();
        Assert.Equal([223851u, 402290], picked); // not the benchmark nobody owns, not the depot no license grants
    }

    [Fact]
    public void Merged_library_with_owners_family_sharing_and_depot_mapping()
    {
        var apps = Fixtures.All().Values.ToList();
        var dlc = new AppInfo(2279721, 1, "CS2 Armory", "dlc", 730, null, null, null, [], [], [], [], null);
        apps.Add(dlc);
        var packages = new List<PackageInfo>
        {
            new(1, 1, [730, 440], []),
            new(2, 1, [2279721], []),
        };
        var tristan = Acc(1, 10, 1001, "tristan");
        var lena = Acc(2, 20, 1002, "lena");
        var licenses = new List<(long, uint, uint)>
        {
            (1, 1, 1001),
            (2, 1, 1001), // Lena borrows from Tristan's family library
            (2, 2, 1002),
        };
        var snap = SteamLibrary.Build(apps, packages, licenses, [tristan, lena]);

        Assert.Equal([730u, 440], snap.Games); // by name: Counter-Strike 2, Team Fortress 2
        var owners = snap.OwnersOf(730);
        Assert.Equal(2, owners.Count);
        Assert.False(owners.Single(o => o.AccountId == 1).Family);
        Assert.True(owners.Single(o => o.AccountId == 2).Family);
        Assert.Contains(2279721u, snap.OwnedDlcs(snap.Apps[730]));

        // depots belong to their game; DLC depots too; shared redistributables to their own app
        Assert.Equal(730u, snap.DepotGame[2347770]);
        Assert.Equal(730u, snap.DepotGame[2347779]);
        Assert.Equal(228980u, snap.DepotGame[228990]);
        Assert.Equal(440u, snap.DepotGame[446]);
    }

    [Fact]
    public void The_catalog_for_the_cache_view()
    {
        var lib = new SteamLibrary(null!);
        lib.Use(SteamLibrary.Build(Fixtures.All().Values.ToList(), [new(1, 1, [440], [])], [(1, 1, 0)], [Acc(1, 1, 5, "x")]));
        var info = lib.ForGroup("steam", "446");
        Assert.NotNull(info);
        Assert.Equal("440", info.Id);
        Assert.Equal("Team Fortress 2", info.Name);
        Assert.Null(lib.ForGroup("blizzard", "446"));
        Assert.Null(lib.ForGroup("steam", "999999"));
        var groups = lib.GroupsOf("steam", "440");
        Assert.Contains("446", groups);
        Assert.Contains("441", groups);
        Assert.DoesNotContain("228990", groups); // shared by many games, not this game's own
    }
}
