using Gamestash.Steam;
using SteamKit2;

namespace Gamestash.Tests.Steam;

public sealed class PicsTests
{
    [Fact]
    public void Reads_a_game_with_shared_installs_dlc_and_branches()
    {
        var cs2 = Fixtures.App(730);
        Assert.Equal("Counter-Strike 2", cs2.Name);
        Assert.True(cs2.IsGame);
        Assert.Equal($"{Pics.ImageBase}/730/162664aa5da85f418105350c5d67ca565f6c3713/header.jpg", cs2.HeaderImage);
        Assert.Equal($"{Pics.ImageBase}/730/library_600x900.jpg", cs2.Capsule);
        Assert.Contains("german", cs2.Languages);
        Assert.Equal([1490530u, 1766730, 2279720, 2279721], cs2.Dlcs);

        var redist = cs2.Depots.Single(d => d.DepotId == 228990);
        Assert.Equal(228980u, redist.FromApp);
        Assert.True(redist.SharedInstall);
        Assert.Equal(["windows"], redist.Os);
        Assert.Empty(redist.Manifests);

        var main = cs2.Depots.Single(d => d.DepotId == 2347770);
        Assert.Equal("64", main.Arch);
        Assert.Empty(main.Os);
        Assert.Equal(new ManifestRef(5924479096069937098, 68011002523, 58174828512), main.Manifests["public"]);

        var dlc = cs2.Depots.Single(d => d.DepotId == 2347779);
        Assert.Equal(2279721u, dlc.DlcAppId);

        var pub = cs2.Branches.Single(b => b.Name == "public");
        Assert.Equal(26879581u, pub.BuildId);
        Assert.Equal("Legacy Version of CS:GO", cs2.Branches.Single(b => b.Name == "csgo_legacy").Description);
        Assert.False(cs2.Preloadable);
    }

    [Fact]
    public void Reads_language_and_low_violence_depots()
    {
        var tf2 = Fixtures.App(440);
        Assert.Equal("german", tf2.Depots.Single(d => d.DepotId == 446).Language);
        Assert.True(tf2.Depots.Single(d => d.DepotId == 444).LowViolence);
        Assert.Equal(["macos"], tf2.Depots.Single(d => d.DepotId == 232252).Os);
        // an old app without a hashed image name: the plain file in the app's folder
        Assert.Equal($"{Pics.ImageBase}/1007/header.jpg", Fixtures.App(1007).HeaderImage);
        Assert.Equal("tool", Fixtures.App(1007).Type);
    }

    [Fact]
    public void Reads_a_package()
    {
        var p = Pics.ParsePackage(17906, 5, Fixtures.Kv("package_17906.vdf"));
        Assert.Contains(440u, p.AppIds);
        Assert.Contains(730u, p.AppIds);
        Assert.Contains(1007u, p.AppIds);
        Assert.Equal(p.AppIds.Count, p.AppIds.Distinct().Count());
    }

    [Fact]
    public void Older_manifest_format_with_the_gid_as_value()
    {
        var kv = KeyValue.LoadFromString("""
            "appinfo" { "common" { "name" "Old" "type" "Game" "releasestate" "preloadonly" }
              "depots" { "501" { "maxsize" "1000" "manifests" { "public" "123456789" } } } }
            """)!;
        var app = Pics.ParseApp(500, 9, kv);
        Assert.Equal(123456789ul, app.Depots.Single().Manifests["public"].Gid);
        Assert.Equal(1000, app.Depots.Single().Manifests["public"].Size);
        Assert.Equal("preloadonly", app.ReleaseState);
        // no download size known in the old format: not offered as a preload
        Assert.False(app.Preloadable);
    }

    [Fact]
    public void A_preloadable_game()
    {
        var kv = KeyValue.LoadFromString("""
            "appinfo" { "common" { "name" "Soon" "type" "Game" "releasestate" "preloadonly" }
              "depots" { "601" { "manifests" { "public" { "gid" "42" "size" "200" "download" "100" } } } } }
            """)!;
        Assert.True(Pics.ParseApp(600, 1, kv).Preloadable);
    }
}
