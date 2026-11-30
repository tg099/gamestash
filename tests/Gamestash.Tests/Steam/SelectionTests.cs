using Gamestash.Steam;

namespace Gamestash.Tests.Steam;

public sealed class SelectionTests
{
    private static readonly IReadOnlyDictionary<uint, AppInfo> Apps = Fixtures.All();
    private static readonly GameSettings Defaults = GameSettings.Of(new SteamDefaults(), null);

    private static List<uint> Select(uint app, GameSettings s, params uint[] ownedDlcs) =>
        DepotSelector.Select(Apps[app], s, id => Apps.GetValueOrDefault(id), ownedDlcs.ToHashSet()).Select(d => d.DepotId).ToList();

    [Fact]
    public void Windows_german_and_english_with_the_redistributables()
    {
        var tf2 = Select(440, Defaults);
        Assert.Equal([228990u, 441, 440, 232251, 446], tf2);

        var sel = DepotSelector.Select(Apps[440], Defaults, id => Apps.GetValueOrDefault(id), new HashSet<uint>());
        var redist = sel.Single(d => d.DepotId == 228990);
        // the manifest of a shared install comes from the redistributables app
        Assert.True(redist.Shared);
        Assert.Equal(228980u, redist.AppId);
        Assert.Equal(Apps[228980].Depots.Single(d => d.DepotId == 228990).Manifests["public"], redist.Manifest);
    }

    [Fact]
    public void Other_os_china_and_empty_depots_are_left_out()
    {
        var cs2 = Select(730, Defaults);
        Assert.Contains(2347770u, cs2);   // 64-bit, every OS
        Assert.Contains(2347771u, cs2);   // Windows
        Assert.Contains(228988u, cs2);
        Assert.DoesNotContain(2347772u, cs2); // macOS
        Assert.DoesNotContain(2347773u, cs2); // Linux
        Assert.DoesNotContain(2347775u, cs2); // no manifest
        Assert.DoesNotContain(733u, cs2);
        Assert.DoesNotContain(2347779u, cs2); // DLC nobody owns
    }

    [Fact]
    public void Only_depots_a_license_grants()
    {
        // CS2's package: the old CS:GO depots 736–738 are listed in the app, but no license grants them
        HashSet<uint> licensed = [731, 732, 733, 734, 735, 2347770, 2347771, 2347772, 2347773, 2347774, 2347779];
        var cs2 = DepotSelector.Select(Apps[730], Defaults, id => Apps.GetValueOrDefault(id), new HashSet<uint>(), licensed).Select(d => d.DepotId).ToList();
        Assert.Contains(2347770u, cs2);
        Assert.Contains(2347771u, cs2);
        Assert.Contains(228988u, cs2); // shared redistributables come from another app's license
        Assert.Contains(736u, Select(730, Defaults)); // without the licenses it would be picked
        Assert.DoesNotContain(736u, cs2);
        Assert.DoesNotContain(738u, cs2);

        // license lists that don't mention the game at all (packages without depot lists): no filter
        var unknown = DepotSelector.Select(Apps[730], Defaults, id => Apps.GetValueOrDefault(id), new HashSet<uint>(), new HashSet<uint> { 1 });
        Assert.Equal(Select(730, Defaults), unknown.Select(d => d.DepotId).ToList());
    }

    [Fact]
    public void Owned_dlc_and_the_chosen_ones()
    {
        Assert.Contains(2347779u, Select(730, Defaults, 2279721));
        var none = Defaults with { Dlcs = [] };
        Assert.DoesNotContain(2347779u, Select(730, none, 2279721));
        // choosing a DLC nobody owns changes nothing
        var notOwned = Defaults with { Dlcs = [2279721] };
        Assert.DoesNotContain(2347779u, Select(730, notOwned));
    }

    [Fact]
    public void More_languages_and_linux()
    {
        var withRussian = Defaults with { Languages = ["german", "english", "russian"] };
        Assert.Contains(445u, Select(440, withRussian));
        var linux = Defaults with { Os = ["linux"] };
        var tf2 = Select(440, linux);
        Assert.Contains(232253u, tf2);
        Assert.DoesNotContain(232251u, tf2);
        Assert.DoesNotContain(228990u, tf2); // redistributables are Windows only
    }

    [Fact]
    public void A_beta_branch_falls_back_to_public_for_depots_it_does_not_change()
    {
        var beta = Defaults with { Branch = "1.40.8.8" };
        var sel = DepotSelector.Select(Apps[730], beta, id => Apps.GetValueOrDefault(id), new HashSet<uint>());
        var main = sel.Single(d => d.DepotId == 2347770);
        Assert.Equal("1.40.8.8", main.Branch);
        Assert.Equal(5023020258185551340ul, main.Manifest.Gid);
        var unchanged = sel.Single(d => d.DepotId == 2347777);
        Assert.Equal("public", unchanged.Branch);
        Assert.Equal(2185966529863167547ul, unchanged.Manifest.Gid);
    }

    [Fact]
    public void Prefers_64_bit_depots()
    {
        var app = new AppInfo(9, 1, "x", "game", null, null, null, null, [], [
            new DepotInfo(91, null, ["windows"], "32", null, false, null, null, null, false, new Dictionary<string, ManifestRef> { ["public"] = new(1, 10, 10) }),
            new DepotInfo(92, null, ["windows"], "64", null, false, null, null, null, false, new Dictionary<string, ManifestRef> { ["public"] = new(2, 10, 10) }),
            new DepotInfo(93, null, [], null, null, false, null, null, null, false, new Dictionary<string, ManifestRef> { ["public"] = new(3, 10, 10) }),
        ], [], [], null);
        Assert.Equal([92u, 93], DepotSelector.Select(app, Defaults, _ => null, new HashSet<uint>()).Select(d => d.DepotId));
    }

    [Fact]
    public void Per_game_overrides_beat_the_defaults()
    {
        var d = new SteamDefaults { UpdateMode = UpdateModes.Ask, PlayedDays = 10 };
        var s = GameSettings.Of(d, new GameOverride { UpdateMode = UpdateModes.Never, Languages = ["french"] });
        Assert.Equal(UpdateModes.Never, s.UpdateMode);
        Assert.Equal(10, s.PlayedDays);
        Assert.Equal(["french"], s.Languages);
        Assert.Equal(["windows"], s.Os);
        Assert.Equal("public", s.Branch);
        // an unknown mode in stored data falls back to the default
        Assert.Equal(UpdateModes.Ask, GameSettings.Of(d, new GameOverride { UpdateMode = "sometimes" }).UpdateMode);
    }
}
