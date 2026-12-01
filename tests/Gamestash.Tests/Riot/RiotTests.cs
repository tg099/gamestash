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
    public void The_plan_has_shared_files_windows_files_and_the_chosen_language()
    {
        // game: bundle A holds a shared chunk and the German one, bundle B the French one and a Windows
        // file's chunk, bundle C (2.5 MiB) a second copy of the shared chunk at its end
        var game = RmanManifest.Parse(Rman.Build(2,
            bundles:
            [
                (0xA, [(1, (uint)MiB, 0u), (2, 1000u, 0u)]),
                (0xB, [(3, 3000u, 0u), (4, 500u, 0u)]),
                (0xC, [(9, (uint)(2 * MiB), 0u), (1, (uint)(MiB / 2), 0u)]),
            ],
            languages: [(1, "windows"), (2, "de_DE"), (3, "fr_FR")],
            files: [(1, "Map11.wad.client", 0UL, [1]), (2, "Aatrox.de_DE.wad.client", 2UL, [2]), (3, "Aatrox.fr_FR.wad.client", 4UL, [3]), (4, "Bootstrap.windows.wad.client", 1UL, [4]), (5, "unused", 0UL, [])]));
        var client = RmanManifest.Parse(Rman.Build(3,
            bundles: [(0xD, [(7, 400u, 0u), (8, 600u, 0u)])],
            languages: [(1, "de_DE"), (2, "ko_KR")],
            files: [(1, "LeagueClient.exe", 0UL, [7]), (2, "ko_KR-assets.wad", 2UL, [8])]));

        var plan = RiotPlatform.Plan("16.23.1 · X", client, game, null);

        Assert.True(plan.Complete);
        Assert.Equal(["lol.dyn.riotcdn.net"], plan.Groups);
        // German is the default; Korean only exists in the client, French only in the game
        Assert.Equal(["de_DE"], plan.Options.Where(o => o.Default).Select(o => o.Id));
        Assert.Equal(["de_DE", "fr_FR", "ko_KR"], plan.Options.Select(o => o.Id));
        Assert.Equal(3000, plan.Options.Single(o => o.Id == "fr_FR").Size);
        var items = plan.Items.ToDictionary(i => i.Path);
        Assert.Equal("0-1", items["/channels/public/bundles/000000000000000A.bundle"].Slices);
        // only the Windows chunk of B, which lies in its first slice
        Assert.Equal("0", items["/channels/public/bundles/000000000000000B.bundle"].Slices);
        Assert.Equal(3500, items["/channels/public/bundles/000000000000000B.bundle"].Size);
        // the second copy of the shared chunk: slice 2 of C, which ends half a MiB in
        Assert.Equal("2", items["/channels/public/bundles/000000000000000C.bundle"].Slices);
        Assert.Equal(MiB / 2, items["/channels/public/bundles/000000000000000C.bundle"].Size);
        Assert.Equal("0", items["/channels/public/bundles/000000000000000D.bundle"].Slices);
        Assert.Equal(4, plan.Items.Count);
        Assert.All(plan.Items, i => Assert.Equal("lol.dyn.riotcdn.net", i.Host));
        Assert.Equal([400L, MiB + 1000 + 500], plan.Parts.Select(p => p.Size));

        var french = RiotPlatform.Plan("v", client, game, ["fr_FR", "xx_XX"]);
        Assert.Equal("0", french.Items.Single(i => i.Path.EndsWith("B.bundle", StringComparison.Ordinal)).Slices);
        Assert.Equal(3500, french.Items.Single(i => i.Path.EndsWith("B.bundle", StringComparison.Ordinal)).Size);
        Assert.Equal("0", french.Items.Single(i => i.Path.EndsWith("A.bundle", StringComparison.Ordinal)).Slices);
    }

    [Fact]
    public void The_configuration_names_the_client_manifest_and_the_release_list()
    {
        const string json = """
        {"keystone.products.league_of_legends.patchlines.live":{"platforms":{"win":{"configurations":[
          {"id":"KR","patch_url":"https://lol.secure.dyn.riotcdn.net/channels/public/releases/0DA37F88D3B2C10F.manifest"},
          {"id":"EUW","patch_url":"https://x/old.manifest",
           "patch_artifacts":[
             {"id":"league_client","type":"patch_url","patch_url":"https://lol.secure.dyn.riotcdn.net/channels/public/releases/C6D6240C704B9A8F.manifest"},
             {"id":"game_client","type":"patchsieve","patchsieve":{"product":"lol","version_set":"EUW1","parameters":{"artifact_type_id":"lol-game-client","platform":"windows"}}}],
           "secondary_patchlines":[{"id":"game_patch","url":"https://lol.secure.dyn.riotcdn.net/channels/public/releases/A7C273F1209CB831.manifest"}]}
        ]}}}}
        """;
        using var doc = JsonDocument.Parse(json);
        var (client, sieve, fallback) = RiotPlatform.ReadConfig(doc.RootElement, "EUW");
        Assert.Equal("https://lol.secure.dyn.riotcdn.net/channels/public/releases/C6D6240C704B9A8F.manifest", client);
        Assert.Equal("https://sieve.services.riotcdn.net/api/v1/products/lol/version-sets/EUW1?q[artifact_type_id]=lol-game-client&q[platform]=windows", sieve);
        Assert.EndsWith("A7C273F1209CB831.manifest", fallback);
        Assert.Equal("/channels/public/releases/C6D6240C704B9A8F.manifest", RiotPlatform.ManifestPath(client));
        Assert.Throws<InvalidDataException>(() => RiotPlatform.ManifestPath("https://x/../etc.manifest"));

        using var empty = JsonDocument.Parse("{}");
        Assert.Throws<InvalidDataException>(() => RiotPlatform.ReadConfig(empty.RootElement, "EUW"));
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
        Assert.Equal(new Version(18, 6, 0, 5895859), RiotPlatform.ParseVersion("rls-18.6.0.5895859.Set18FullPC.Shipping.live"));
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
