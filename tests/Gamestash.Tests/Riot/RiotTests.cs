using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Gamestash.Prefill;
using Gamestash.Riot;

namespace Gamestash.Tests.Riot;

public sealed class RiotTests
{
    private const int MiB = 1 << 20;

    [Fact]
    public void A_manifest_is_read_with_bundles_languages_and_files()
    {
        var m = RmanManifest.Parse(Rman.Build(0xC6D6240C704B9A8F,
            bundles: [(0xB1, [(0x11, 100u, 200u), (0x12, 50u, 60u)])],
            languages: [(1, "windows"), (2, "de_DE")],
            files: [(1, "Game.exe", 0UL, [0x11]), (2, "Aatrox.de_DE.wad.client", 2UL, [0x12, 0x11])]));

        Assert.Equal(0xC6D6240C704B9A8FUL, m.Id);
        var b = Assert.Single(m.Bundles);
        Assert.Equal(0xB1UL, b.Id);
        Assert.Equal([new RmanChunk(0x11, 100, 200), new RmanChunk(0x12, 50, 60)], b.Chunks);
        Assert.Equal(["windows", "de_DE"], m.Languages.Select(l => l.Name));
        Assert.Equal(2UL, RmanManifest.FlagOf(m.Languages[1]));
        Assert.Equal("Aatrox.de_DE.wad.client", m.Files[1].Name);
        Assert.Equal(2UL, m.Files[1].LanguageFlags);
        Assert.Equal([0x12UL, 0x11UL], m.Files[1].ChunkIds);
        Assert.Equal(260u, m.Files[1].Size);
    }

    [Fact]
    public void Broken_manifests_are_refused()
    {
        Assert.Throws<InvalidDataException>(() => RmanManifest.Parse("RMAX"u8.ToArray().Concat(new byte[40]).ToArray()));
        var good = Rman.Build(1, [], [], []);
        Assert.Throws<InvalidDataException>(() => RmanManifest.Parse(good.AsSpan(0, good.Length - 5)));
    }

    [Fact]
    public void The_plan_has_shared_files_tagged_files_and_the_chosen_language()
    {
        // game: bundle A holds a shared chunk and the German one, bundle B the French one and a Windows
        // file's chunk, bundle C (2.5 MiB) a second copy of the shared chunk at its end
        var game = RmanManifest.Parse(Rman.Build(2,
            bundles:
            [
                (0xA, [(1, (uint)MiB, 0u), (2, 1000u, 0u)]),
                (0xB, [(3, 3000u, 0u), (4, 500u, 0u), (5, 700u, 0u)]),
                (0xC, [(9, (uint)(2 * MiB), 0u), (1, (uint)(MiB / 2), 0u)]),
            ],
            languages: [(1, "windows"), (2, "de_DE"), (3, "fr_FR"), (4, "krrating")],
            files: [(1, "Map11.wad.client", 0UL, [1]), (2, "Aatrox.de_DE.wad.client", 2UL, [2]), (3, "Aatrox.fr_FR.wad.client", 4UL, [3]),
                (4, "Bootstrap.windows.wad.client", 1UL, [4]), (5, "Korean rating", 8UL, [5]), (6, "unused", 0UL, [])]));
        var client = RmanManifest.Parse(Rman.Build(3,
            bundles: [(0xD, [(7, 400u, 0u), (8, 600u, 0u)])],
            languages: [(1, "de_DE"), (2, "ko_KR")],
            files: [(1, "LeagueClient.exe", 0UL, [7]), (2, "ko_KR-assets.wad", 2UL, [8])]));
        PlatformPlanFor(null, out var plan);

        Assert.True(plan.Complete);
        Assert.Equal(["lol.dyn.riotcdn.net"], plan.Groups);
        // German is the default; Korean only exists in the client, French only in the game; tags aren't languages
        Assert.Equal(["de_DE"], plan.Options.Where(o => o.Default).Select(o => o.Id));
        Assert.Equal(["de_DE", "fr_FR", "ko_KR"], plan.Options.Select(o => o.Id));
        Assert.Equal(3000, plan.Options.Single(o => o.Id == "fr_FR").Size);
        var items = plan.Items.ToDictionary(i => i.Path);
        Assert.Equal("0-1", items["/channels/public/bundles/000000000000000A.bundle"].Slices);
        // only the Windows chunk of B, which lies in its first slice (not the Korean rating)
        Assert.Equal("0", items["/channels/public/bundles/000000000000000B.bundle"].Slices);
        Assert.Equal(4200, items["/channels/public/bundles/000000000000000B.bundle"].Size);
        // the second copy of the shared chunk: slice 2 of C, which ends half a MiB in
        Assert.Equal("2", items["/channels/public/bundles/000000000000000C.bundle"].Slices);
        Assert.Equal(MiB / 2, items["/channels/public/bundles/000000000000000C.bundle"].Size);
        Assert.Equal("0", items["/channels/public/bundles/000000000000000D.bundle"].Slices);
        Assert.Equal(4, plan.Items.Count);
        Assert.All(plan.Items, i => Assert.Equal("lol.dyn.riotcdn.net", i.Host));
        Assert.Equal(["League Client", "League of Legends"], plan.Parts.Select(p => p.Name));
        // parts add up to what loading costs (whole slices), in the proportion of their data
        Assert.InRange(plan.Parts.Sum(p => p.Size) - plan.Items.Sum(i => i.Size), -1, 1);
        Assert.True(plan.Parts[0].Size < plan.Parts[1].Size);

        PlatformPlanFor(["fr_FR", "xx_XX"], out var french);
        var frenchB = french.Items.Single(i => i.Path.EndsWith("B.bundle", StringComparison.Ordinal));
        Assert.Equal("0", frenchB.Slices);
        Assert.Equal(4200, frenchB.Size);
        Assert.Equal("0", french.Items.Single(i => i.Path.EndsWith("A.bundle", StringComparison.Ordinal)).Slices);

        void PlatformPlanFor(IReadOnlyList<string>? choices, out Gamestash.Platforms.PlatformPlan p) => p = RiotPlatform.Plan("16.23.1 · X",
            [new("League Client", client, "lol.dyn.riotcdn.net", ["windows"]), new("League of Legends", game, "lol.dyn.riotcdn.net", ["windows"])], choices);
    }

    private const string LeagueConfig = """
        {"keystone.products.league_of_legends.patchlines.live":{
          "metadata":{"default":{"full_name":"League of Legends","default_theme_manifest":"https://lol.secure.dyn.riotcdn.net/channels/public/rccontent/theme/manifest_default.json"}},
          "platforms":{"win":{"configurations":[
          {"id":"KR","patch_url":"https://lol.secure.dyn.riotcdn.net/channels/public/releases/0DA37F88D3B2C10F.manifest"},
          {"id":"EUW","patch_url":"https://x/old.manifest","locale_data":{"available_locales":["de_DE","en_GB","fr_FR","not a locale"],"default_locale":"en_GB"},
           "patch_artifacts":[
             {"id":"league_client","type":"patch_url","patch_url":"https://lol.secure.dyn.riotcdn.net/channels/public/releases/C6D6240C704B9A8F.manifest"},
             {"id":"game_client","type":"patchsieve","tags":["windows"],"patchsieve":{"product":"lol","version_set":"EUW1","parameters":{"artifact_type_id":"lol-game-client","platform":"windows"}}}]}
        ]}}}}
        """;

    [Fact]
    public void The_configuration_names_the_manifests_of_the_region()
    {
        using var doc = JsonDocument.Parse(LeagueConfig);
        var p = RiotPlatform.ReadProduct(doc.RootElement, "league_of_legends", "EUW", "DEU");
        Assert.Equal("League of Legends", p.Name);
        Assert.EndsWith("manifest_default.json", p.Theme);
        Assert.Equal(["league_client", "game_client"], p.Artifacts.Select(a => a.Id));
        Assert.Equal("https://lol.secure.dyn.riotcdn.net/channels/public/releases/C6D6240C704B9A8F.manifest", p.Artifacts[0].Manifest);
        Assert.Null(p.Artifacts[1].Manifest);
        Assert.Equal("https://sieve.services.riotcdn.net/api/v1/products/lol/version-sets/EUW1?q[artifact_type_id]=lol-game-client&q[platform]=windows", p.Artifacts[1].Sieve);
        Assert.Contains("windows", p.Artifacts[1].Tags);
        // the languages to choose from before the file lists are read
        Assert.Equal(["de_DE", "en_GB", "fr_FR"], p.Locales);
        Assert.Equal("/channels/public/releases/C6D6240C704B9A8F.manifest", RiotPlatform.ManifestPath(p.Artifacts[0].Manifest!));
        Assert.Equal("lol.dyn.riotcdn.net", RiotPlatform.HostOf(p.Artifacts[0].Manifest!));
        Assert.Throws<InvalidDataException>(() => RiotPlatform.ManifestPath("https://x/../etc.manifest"));
        Assert.Throws<InvalidDataException>(() => RiotPlatform.HostOf("https://example.com/channels/public/releases/C6D6240C704B9A8F.manifest"));

        using var empty = JsonDocument.Parse("{}");
        Assert.Throws<InvalidDataException>(() => RiotPlatform.ReadProduct(empty.RootElement, "league_of_legends", "EUW", "DEU"));
    }

    [Fact]
    public void Tags_by_country_apply_where_the_pcs_are()
    {
        const string json = """
        {"keystone.products.valorant.patchlines.live":{"metadata":{"default":{"full_name":"VALORANT"}},"platforms":{"win":{"configurations":[
          {"id":"na","patch_url":"https://valorant.secure.dyn.riotcdn.net/channels/public/releases/1111111111111111.manifest"},
          {"id":"eu","patch_url":"https://valorant.secure.dyn.riotcdn.net/channels/public/releases/C63CEA38FDBDC2A5.manifest","tags":[],
           "dynamic_tags":[{"heuristics":{"countries":["AUT","DEU"]},"tags":["mature"]},{"heuristics":{"countries":["KOR"]},"tags":["krrating"]},
                           {"heuristics":{"countries":["DEU"],"age":"18"},"tags":["unknown_rule"]}]}
        ]}}}}
        """;
        using var doc = JsonDocument.Parse(json);
        var p = RiotPlatform.ReadProduct(doc.RootElement, "valorant", "EUW", "DEU");
        var a = Assert.Single(p.Artifacts);
        Assert.EndsWith("C63CEA38FDBDC2A5.manifest", a.Manifest);
        Assert.Contains("mature", a.Tags);
        Assert.DoesNotContain("krrating", a.Tags);
        Assert.DoesNotContain("unknown_rule", a.Tags);
        Assert.Equal("valorant.dyn.riotcdn.net", RiotPlatform.HostOf(a.Manifest!));
    }

    [Fact]
    public void The_library_card_comes_from_the_theme()
    {
        using var lol = JsonDocument.Parse("""{"game_library":{"game_card_image":"SN2024_Game_Card.jpg"}}""");
        Assert.Equal("https://lol.secure.dyn.riotcdn.net/channels/public/rccontent/theme/SN2024_Game_Card.jpg",
            RiotPlatform.CardOf(lol.RootElement, new Uri("https://lol.secure.dyn.riotcdn.net/channels/public/rccontent/theme/manifest_default.json")));
        using var val = JsonDocument.Parse("""{"game_library":{"game_card_image":"../game-card-image.png"}}""");
        Assert.Equal("https://valorant.secure.dyn.riotcdn.net/channels/public/rccontent/theme/game-card-image.png",
            RiotPlatform.CardOf(val.RootElement, new Uri("https://valorant.secure.dyn.riotcdn.net/channels/public/rccontent/theme/03/manifest.json")));
        using var none = JsonDocument.Parse("""{"game_library":{"game_card_image":"http://elsewhere/x.png"}}""");
        Assert.Null(RiotPlatform.CardOf(none.RootElement, new Uri("https://h/theme/manifest.json")));
    }

    [Fact]
    public void The_newest_release_is_taken()
    {
        const string json = """
        {"releases":[
          {"release":{"labels":{"riot:artifact_version_id":{"values":["16.23.8406595+branch.releases-16-23"]}}},"download":{"url":"https://h/releases/B28560A41900DCFC.manifest"}},
          {"release":{"labels":{"riot:artifact_version_id":{"values":["16.23.8418428+branch.releases-16-23"]}}},"download":{"url":"https://h/releases/B0ED5C855D4CB960.manifest"}},
          {"release":{"labels":{"riot:artifact_version_id":{"values":["garbage"]}}},"download":{"url":"https://h/releases/0000000000000000.manifest"}},
          {"release":{"labels":{"riot:artifact_version_id":{"values":["16.9.1"]}}},"download":{"url":"https://h/releases/1111111111111111.manifest"}}
        ]}
        """;
        using var doc = JsonDocument.Parse(json);
        var (manifest, version) = RiotPlatform.NewestRelease(doc.RootElement);
        Assert.EndsWith("B0ED5C855D4CB960.manifest", manifest);
        Assert.Equal("16.23.8418428", version);
        Assert.Equal("18.6.0.5895859", RiotPlatform.ParseVersion("rls-18.6.0.5895859.Set18FullPC.Shipping.live")!.Value.Text);
        // 2XKO numbers its builds
        Assert.Equal("6006946", RiotPlatform.ParseVersion("6006946")!.Value.Text);
        Assert.True(RiotPlatform.ParseVersion("6006946")!.Value.Order > RiotPlatform.ParseVersion("5091297")!.Value.Order);
    }

    [Fact]
    public void NewestRelease_prefers_last_element_on_hotfix_tie_and_handles_invalid_value_kinds()
    {
        const string json = """
        {"releases":[
          {"release":{"labels":{"riot:artifact_version_id":{"values":[123]}}},"download":{"url":"https://h/releases/0000000000000001.manifest"}},
          {"release":null,"download":{"url":"https://h/releases/0000000000000002.manifest"}},
          {"release":{"labels":{"riot:artifact_version_id":{"values":["16.23.8418428+branch.a"]}}},"download":{"url":"https://h/releases/AAAAAAAAAAAAAAAA.manifest"}},
          {"release":{"labels":{"riot:artifact_version_id":{"values":["16.23.8418428+branch.hotfix"]}}},"download":{"url":"https://h/releases/BBBBBBBBBBBBBBBB.manifest"}}
        ]}
        """;
        using var doc = JsonDocument.Parse(json);
        var (manifest, version) = RiotPlatform.NewestRelease(doc.RootElement);
        Assert.EndsWith("BBBBBBBBBBBBBBBB.manifest", manifest);
        Assert.Equal("16.23.8418428", version);
    }

    [Fact]
    public void ManifestPath_preserves_validated_path_and_casing()
    {
        Assert.Equal("/channels/public/releases/c6d6240c704b9a8f.manifest",
            RiotPlatform.ManifestPath("https://lol.secure.dyn.riotcdn.net/channels/public/releases/c6d6240c704b9a8f.manifest"));
        Assert.Equal("/channels/custom/releases/C6D6240C704B9A8F.manifest",
            RiotPlatform.ManifestPath("https://lol.secure.dyn.riotcdn.net/channels/custom/releases/C6D6240C704B9A8F.manifest"));
        Assert.Throws<InvalidDataException>(() => RiotPlatform.ManifestPath("not-a-url"));
    }

    [Fact]
    public void Plan_matches_tags_case_insensitively()
    {
        var manifest = RmanManifest.Parse(Rman.Build(10,
            bundles: [(0xA, [(1, 100u, 0u), (2, 200u, 0u)])],
            languages: [(1, "windows"), (2, "mature")],
            files: [(1, "Win.wad", 1UL, [1]), (2, "Mature.wad", 2UL, [2])]));
        var plan = RiotPlatform.Plan("1.0", [new("Game", manifest, "valorant.dyn.riotcdn.net", ["WINDOWS", "MaTuRe"])], null);
        Assert.Equal(300, plan.Size);
    }
}

/// <summary>Writes small RMAN files: header, zstd, and a FlatBuffer laid out the way the reader expects.</summary>
internal static class Rman
{
    public static byte[] Build(ulong id,
        (ulong Id, (ulong Id, uint Compressed, uint Uncompressed)[] Chunks)[] bundles,
        (byte Id, string Name)[] languages,
        (ulong Id, string Name, ulong Flags, ulong[] Chunks)[] files)
    {
        var sizes = bundles.SelectMany(b => b.Chunks).GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First().Uncompressed);
        var body = new Table(
            (0, new TableList(bundles.Select(b => new Table((0, b.Id), (1, new TableList(b.Chunks.Select(c => new Table((0, c.Id), (1, c.Compressed), (2, c.Uncompressed))).ToArray())))).ToArray())),
            (1, new TableList(languages.Select(l => new Table((0, l.Id), (1, l.Name))).ToArray())),
            (2, new TableList(files.Select(f => new Table((0, f.Id), (1, 0UL), (2, (uint)f.Chunks.Sum(c => sizes.GetValueOrDefault(c))), (3, f.Name), (4, f.Flags), (7, f.Chunks))).ToArray())));
        var buf = new List<byte>(new byte[4]);
        var at = Write(buf, body);
        Patch(buf, 0, at);
        var raw = buf.ToArray();

        using var z = new ZstdSharp.Compressor();
        var packed = z.Wrap(raw).ToArray();
        var file = new byte[28 + packed.Length];
        "RMAN"u8.CopyTo(file);
        file[4] = 2;
        file[5] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(8), 28);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(12), (uint)packed.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(16), id);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(24), (uint)raw.Length);
        packed.CopyTo(file, 28);
        return file;
    }

    private sealed record Table(params (int Index, object Value)[] Fields);

    private sealed record TableList(Table[] Items);

    private static void Patch(List<byte> buf, int at, int target)
    {
        var v = BitConverter.GetBytes((uint)(target - at));
        for (var i = 0; i < 4; i++) buf[at + i] = v[i];
    }

    /// <summary>Writes a table (vtable first, then the table, then what it points to); returns where the table starts.</summary>
    private static int Write(List<byte> buf, Table t)
    {
        var inline = t.Fields.Select(f => (f.Index, Bytes: f.Value switch
        {
            byte b => new[] { b },
            uint u => BitConverter.GetBytes(u),
            ulong u => BitConverter.GetBytes(u),
            _ => new byte[4],
        }, f.Value)).ToList();
        var slots = t.Fields.Max(f => f.Index) + 1;
        var vtable = buf.Count;
        var offsets = new ushort[slots];
        var pos = 4;
        foreach (var f in inline)
        {
            offsets[f.Index] = (ushort)pos;
            pos += f.Bytes.Length;
        }
        buf.AddRange(BitConverter.GetBytes((ushort)(4 + 2 * slots)));
        buf.AddRange(BitConverter.GetBytes((ushort)pos));
        foreach (var o in offsets) buf.AddRange(BitConverter.GetBytes(o));
        var table = buf.Count;
        buf.AddRange(BitConverter.GetBytes(table - vtable));
        var refs = new List<(int At, object Value)>();
        foreach (var f in inline)
        {
            if (f.Value is not (byte or uint or ulong)) refs.Add((buf.Count, f.Value));
            buf.AddRange(f.Bytes);
        }
        foreach (var (refAt, value) in refs)
        {
            var target = buf.Count;
            switch (value)
            {
                case string s:
                    var b = Encoding.UTF8.GetBytes(s);
                    buf.AddRange(BitConverter.GetBytes(b.Length));
                    buf.AddRange(b);
                    buf.Add(0);
                    break;
                case ulong[] list:
                    buf.AddRange(BitConverter.GetBytes(list.Length));
                    foreach (var u in list) buf.AddRange(BitConverter.GetBytes(u));
                    break;
                case TableList tl:
                    buf.AddRange(BitConverter.GetBytes(tl.Items.Length));
                    var start = buf.Count;
                    buf.AddRange(new byte[4 * tl.Items.Length]);
                    for (var i = 0; i < tl.Items.Length; i++) Patch(buf, start + 4 * i, Write(buf, tl.Items[i]));
                    break;
            }
            Patch(buf, refAt, target);
        }
        return table;
    }
}
