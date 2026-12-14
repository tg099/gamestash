using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Gamestash.Blizzard;
using Gamestash.Epic;
using Gamestash.Proxy;

namespace Gamestash.Tests.Platforms;

public sealed class EpicManifestTests
{
    [Fact]
    public void A_signed_manifest_query_is_passed_on_unchanged()
    {
        // escaping the signature makes the CDN refuse the manifest with 403
        using var doc = System.Text.Json.JsonDocument.Parse("""
            [{"name":"__token__","value":"exp=1796130000~acl=/Builds/Org/o-x/*~hmac=ab12"},{"name":"f","value":"a b+c"}]
            """);
        Assert.Equal("__token__=exp=1796130000~acl=/Builds/Org/o-x/*~hmac=ab12&f=a b+c", EpicApi.SignedQuery(doc.RootElement));
    }

    private static void U32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }

    private static void FString(Stream s, string v)
    {
        if (v.Length == 0)
        {
            U32(s, 0);
            return;
        }
        U32(s, (uint)(v.Length + 1));
        s.Write(Encoding.ASCII.GetBytes(v));
        s.WriteByte(0);
    }

    /// <summary>A binary manifest as Epic writes it: header, zlib body with meta, chunk list and file list.</summary>
    private static byte[] Binary()
    {
        var body = new MemoryStream();
        // meta
        var meta = new MemoryStream();
        meta.WriteByte(1); // data version
        U32(meta, 18); // feature level → ChunksV4
        meta.WriteByte(1);
        U32(meta, 0);
        FString(meta, "Fortnite");
        FString(meta, "++Fortnite+Release-30.00");
        FString(meta, "Game.exe");
        FString(meta, "");
        U32(meta, 0); // prereq ids
        FString(meta, "");
        FString(meta, "");
        FString(meta, "");
        FString(meta, "build-id");
        U32(body, (uint)(meta.Length + 4));
        meta.WriteTo(body);

        // chunk data list
        var cdl = new MemoryStream();
        cdl.WriteByte(3);
        U32(cdl, 2);
        uint[][] guids = [[0x11111111, 0x22222222, 0x33333333, 0x44444444], [0xAAAAAAAA, 0xBBBBBBBB, 0xCCCCCCCC, 0xDDDDDDDD]];
        foreach (var g in guids) foreach (var x in g) U32(cdl, x);
        cdl.Write(BitConverter.GetBytes(0x0123456789ABCDEFUL));
        cdl.Write(BitConverter.GetBytes(0xFEDCBA9876543210UL));
        cdl.Write(new byte[40]); // sha1
        cdl.WriteByte(7);
        cdl.WriteByte(42);
        U32(cdl, 1 << 20);
        U32(cdl, 1 << 20);
        cdl.Write(BitConverter.GetBytes(600_000L));
        cdl.Write(BitConverter.GetBytes(300_000L));
        U32(body, (uint)(cdl.Length + 4));
        cdl.WriteTo(body);

        // file manifest list: one file without tag (chunk 1), one with tag "hd" (chunk 2)
        var fml = new MemoryStream();
        fml.WriteByte(0);
        U32(fml, 2);
        FString(fml, "Game.exe");
        FString(fml, "Textures/HD.pak");
        FString(fml, "");
        FString(fml, "");
        fml.Write(new byte[40]);
        fml.Write(new byte[2]);
        U32(fml, 0);
        U32(fml, 1);
        FString(fml, "hd");
        for (var i = 0; i < 2; i++)
        {
            U32(fml, 1);
            U32(fml, 28);
            foreach (var x in guids[i]) U32(fml, x);
            U32(fml, 0);
            U32(fml, 1000);
        }
        U32(body, (uint)(fml.Length + 4));
        fml.WriteTo(body);

        var raw = body.ToArray();
        var z = new MemoryStream();
        using (var zs = new ZLibStream(z, CompressionLevel.Optimal, leaveOpen: true)) zs.Write(raw);
        var file = new MemoryStream();
        U32(file, 0x44BEC00C);
        U32(file, 41);
        U32(file, (uint)raw.Length);
        U32(file, (uint)z.Length);
        file.Write(new byte[20]);
        file.WriteByte(1); // compressed
        U32(file, 18);
        z.WriteTo(file);
        return file.ToArray();
    }

    [Fact]
    public void A_binary_manifest_gives_the_chunk_paths_the_launcher_asks_for()
    {
        var m = EpicManifest.Parse(Binary());
        Assert.Equal("Fortnite", m.AppName);
        Assert.Equal("++Fortnite+Release-30.00", m.BuildVersion);
        Assert.Equal("ChunksV4", m.ChunkDir);
        Assert.Equal(2, m.Chunks.Count);

        var all = m.ChunksFor(null).ToList();
        Assert.Equal(2, all.Count);
        Assert.Equal("ChunksV4/07/0123456789ABCDEF_11111111222222223333333344444444.chunk", all[0].PathIn(m.ChunkDir));
        Assert.Equal(600_000, all[0].FileSize);

        // leaving out the optional part "hd": only the untagged file's chunk
        var core = Assert.Single(m.ChunksFor(new HashSet<string>()));
        Assert.Equal("11111111222222223333333344444444", core.Guid);
        Assert.Equal(1000, m.TagSizes()["hd"]);
    }

    [Fact]
    public void A_json_manifest_is_read_too()
    {
        const string guid = "0123456789ABCDEF0123456789ABCDEF";
        var json = $$"""
        {"ManifestFileVersion":"013000000000","AppNameString":"Old","BuildVersionString":"1.0",
         "ChunkHashList":{"{{guid}}":"016000000000000000000000"},
         "ChunkFilesizeList":{"{{guid}}":"232003000000000000000000"},
         "FileManifestList":[{"Filename":"a.bin","FileChunkParts":[{"Guid":"{{guid}}","Offset":"000000000000","Size":"232003000000"}],"InstallTags":[]}]}
        """;
        var m = EpicManifest.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal("ChunksV3", m.ChunkDir);
        var c = Assert.Single(m.ChunksFor(null));
        Assert.Equal(16UL, c.Hash);
        Assert.Equal(1000, c.FileSize);
        Assert.InRange(c.Group, 0, 99);
    }

    [Theory]
    [InlineData("{\"redirectUrl\":\"https://x\",\"authorizationCode\":\"0123456789abcdef0123456789ABCDEF\",\"sid\":null}", "0123456789abcdef0123456789abcdef")]
    [InlineData(" 0123456789abcdef0123456789abcdef ", "0123456789abcdef0123456789abcdef")]
    [InlineData("nonsense", null)]
    public void The_code_is_found_in_what_people_paste(string input, string? code) => Assert.Equal(code, EpicAccounts.CodeFrom(input));

    [Fact]
    public void GroupOf_uses_unreals_non_reflected_crc32()
    {
        // Standard CRC-32/BZIP2 (Unreal FCrc::MemCrc_DEPRECATED) check value for "123456789"
        Assert.Equal(0xFC891918u, EpicManifest.MemCrc32("123456789"u8));

        const string guid = "112233445566778899AABBCCDDEEFF00";
        Span<byte> raw = stackalloc byte[16];
        for (var i = 0; i < 4; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(raw[(i * 4)..], Convert.ToUInt32(guid.Substring(i * 8, 8), 16));
        var expected = (byte)(EpicManifest.MemCrc32(raw) % 100);
        Assert.Equal(expected, EpicManifest.GroupOf(guid));
    }

    [Fact]
    public void A_json_manifest_without_chunk_filesize_list_is_read()
    {
        const string guid = "0123456789ABCDEF0123456789ABCDEF";
        var json = $$"""
        {"ManifestFileVersion":"013000000000","AppNameString":"Old","BuildVersionString":"1.0",
         "ChunkHashList":{"{{guid}}":"016000000000000000000000"},
         "FileManifestList":[{"Filename":"a.bin","FileChunkParts":[{"Guid":"{{guid}}","Offset":"000000000000","Size":"232003000000"}],"InstallTags":[]}]}
        """;
        var m = EpicManifest.Parse(Encoding.UTF8.GetBytes(json));
        var c = Assert.Single(m.ChunksFor(null));
        Assert.Equal(0, c.FileSize);
        Assert.Equal(EpicManifest.GroupOf(guid), c.Group);
    }
}

public sealed class TactTests
{
    [Fact]
    public void Blte_plain_and_zlib_blocks_decode()
    {
        Assert.Equal("hello"u8.ToArray(), Blte.Decode([.. "BLTE"u8, 0, 0, 0, 0, (byte)'N', .. "hello"u8]));

        var z = new MemoryStream();
        using (var zs = new ZLibStream(z, CompressionLevel.Optimal, leaveOpen: true)) zs.Write("world"u8);
        byte[] b1 = [(byte)'N', .. "hi "u8];
        byte[] b2 = [(byte)'Z', .. z.ToArray()];
        var head = new MemoryStream();
        head.Write("BLTE"u8);
        var size = 12 + 2 * 24;
        head.Write([(byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size]);
        head.Write([0x0F, 0, 0, 2]);
        Span<byte> e = stackalloc byte[24];
        foreach (var (b, plain) in new[] { (b1, 3), (b2, 5) })
        {
            e.Clear();
            BinaryPrimitives.WriteUInt32BigEndian(e, (uint)b.Length);
            BinaryPrimitives.WriteUInt32BigEndian(e[4..], (uint)plain);
            head.Write(e);
        }
        head.Write(b1);
        head.Write(b2);
        Assert.Equal("hi world"u8.ToArray(), Blte.Decode(head.ToArray()));
    }

    [Fact]
    public void An_archive_index_tells_offset_and_size()
    {
        // one 4 KiB block with two entries, the table of contents and the footer
        var index = new byte[4096 + 16 + 8 + 28];
        UInt128 a = 1, b = UInt128.MaxValue - 5;
        BinaryPrimitives.WriteUInt128BigEndian(index, a);
        BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(16), 500);
        BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(20), 0);
        BinaryPrimitives.WriteUInt128BigEndian(index.AsSpan(24), b);
        BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(40), 70_000);
        BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(44), 3_000_000);
        var f = index.AsSpan(index.Length - 28 + 8);
        f[0] = 1; f[3] = 4; f[4] = 4; f[5] = 4; f[6] = 16; f[7] = 8;
        BinaryPrimitives.WriteUInt32LittleEndian(f[8..], 2);

        var found = new List<(UInt128, long, long)>();
        ArchiveIndex.Find(index, new HashSet<UInt128> { b }, (k, o, s) => found.Add((k, o, s)));
        Assert.Equal([(b, 3_000_000L, 70_000L)], found);
    }

    [Fact]
    public void The_download_manifest_picks_windows_64_bit_and_the_chosen_language()
    {
        // four files: 0 for everyone, 1 German only, 2 English only, 3 macOS only
        var d = new MemoryStream();
        d.Write("DL"u8);
        d.Write([1, 16, 0, 0, 0, 0, 4, 0, 4]);
        for (var i = 0; i < 4; i++)
        {
            var key = new byte[16];
            key[15] = (byte)(i + 1);
            d.Write(key);
            d.Write([0, 0, 0, 0, (byte)(10 * (i + 1)), 0]);
        }
        void Tag(string name, int type, byte mask)
        {
            d.Write(Encoding.ASCII.GetBytes(name));
            d.WriteByte(0);
            d.Write([0, (byte)type, mask]);
        }
        // the type numbers differ between games: languages as 1 and platforms as 2 here, like StarCraft
        Tag("deDE", 1, 0b1101_0000);
        Tag("enUS", 1, 0b1011_0000);
        Tag("Windows", 2, 0b1110_0000);
        Tag("OSX", 2, 0b1001_0000);
        var m = DownloadManifest.Parse(d.ToArray());
        Assert.Equal([0, 1], m.Select(["deDE"]));
        Assert.Equal([0, 1, 2], m.Select(["deDE", "enUS"]));
        Assert.Equal([("deDE", 20L), ("enUS", 30L)], m.Locales().Select(l => (l.Locale, l.Size)));
    }

    [Fact]
    public void Configs_and_tables_are_read()
    {
        var c = TactConfig.Parse("# Build Configuration\n\nroot = aa\ndownload = 11 22\ndownload-size = 100 90\n");
        Assert.Equal("22", c.EKey("download"));
        Assert.Equal(90, c.ESize("download-size"));
        var rows = Psv.Parse("Region!STRING:0|BuildConfig!HEX:16\n## seqn = 5\neu|abc\nus|def\n");
        Assert.Equal("abc", rows.Single(r => r["Region"] == "eu")["BuildConfig"]);
    }

    [Fact]
    public void Nine_byte_ekeys_match_sixteen_byte_archive_indexes_via_masking()
    {
        var d = new MemoryStream();
        d.Write("DL"u8);
        d.Write([1, 9, 0, 0, 0, 0, 2, 0, 0]);
        byte[] prefixA = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x11, 0x22, 0x33];
        byte[] prefixB = [0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90];
        d.Write(prefixA);
        d.Write([0, 0, 0, 0, 100, 0]);
        d.Write(prefixB);
        d.Write([0, 0, 0, 0, 200, 0]);

        var dl = DownloadManifest.Parse(d.ToArray());
        Assert.Equal((byte)9, dl.KeySize);

        var index = new byte[4096 + 16 + 8 + 28];
        byte[] fullA = [.. prefixA, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA];
        fullA.CopyTo(index, 0);
        BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(16), 100);
        BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(20), 4096);
        var f = index.AsSpan(index.Length - 28 + 8);
        f[0] = 1; f[3] = 4; f[4] = 4; f[5] = 4; f[6] = 16; f[7] = 8;
        BinaryPrimitives.WriteUInt32LittleEndian(f[8..], 1);

        var wanted = dl.Entries.Select(e => e.EKey).ToHashSet();
        var archived = new List<(UInt128 Masked, UInt128 Full, long Offset, long Size)>();
        ArchiveIndex.Find(index, wanted, (masked, full, off, sz) => archived.Add((masked, full, off, sz)), dl.KeySize);

        var hit = Assert.Single(archived);
        Assert.Equal(dl.Entries[0].EKey, hit.Masked);
        Assert.Equal(BinaryPrimitives.ReadUInt128BigEndian(fullA), hit.Full);
        Assert.Equal(4096, hit.Offset);
        Assert.Equal(100, hit.Size);
    }

    [Fact]
    public void Archive_index_supports_dynamic_key_size_and_checksum_size()
    {
        const int cs = 4;
        const int keySize = 9;
        var index = new byte[4096 + keySize + cs + (cs * 2 + 12)];
        byte[] key9 = [0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF0, 0x11];
        key9.CopyTo(index, 0);
        BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(keySize), 555);
        var f = index.AsSpan(index.Length - (cs + 12));
        f[0] = 1; f[3] = 4; f[4] = 0; f[5] = 4; f[6] = keySize; f[7] = cs;
        BinaryPrimitives.WriteUInt32LittleEndian(f[8..], 1);

        Span<byte> buf = stackalloc byte[16];
        key9.CopyTo(buf);
        var masked = BinaryPrimitives.ReadUInt128BigEndian(buf);
        var hits = new List<(UInt128 Key, long Offset, long Size)>();
        ArchiveIndex.Find(index, new HashSet<UInt128> { masked }, (k, o, s) => hits.Add((k, o, s)), keySize);

        Assert.Equal([(masked, 0L, 555L)], hits);
    }

    [Fact]
    public void Encoding_table_resolves_truncated_ekeys_to_full_sixteen_byte_keys()
    {
        var data = new byte[22 + 32 + 1024];
        data[0] = (byte)'E';
        data[1] = (byte)'N';
        data[2] = 1;
        data[3] = 16;
        data[4] = 16;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(5), 1);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(7), 1);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(9), 1);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(13), 0);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(18), 0);

        var page = data.AsSpan(22 + 32);
        page[0] = 1;
        byte[] fullEKey = [0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04, 0x05, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x99];
        fullEKey.CopyTo(page.Slice(1 + 5 + 16));

        Span<byte> maskedBuf = stackalloc byte[16];
        fullEKey.AsSpan(0, 9).CopyTo(maskedBuf);
        var masked = BinaryPrimitives.ReadUInt128BigEndian(maskedBuf);

        var resolved = EncodingTable.FindEKeys(data, new HashSet<UInt128> { masked }, 9);
        Assert.Equal(BinaryPrimitives.ReadUInt128BigEndian(fullEKey), resolved[masked]);
    }

    [Fact]
    public void Blizzard_pick_skips_rows_with_empty_required_fields_and_respects_region()
    {
        var rows = Psv.Parse("Region!STRING:0|BuildConfig!HEX:16|CDNConfig!HEX:16\neu||\nus|aaa|bbb\nkr|ccc|ddd\n");
        var pickedEu = BlizzardPlatform.Pick(rows, "Region", "eu", "BuildConfig", "CDNConfig");
        Assert.Equal("us", pickedEu!["Region"]);
        var pickedKr = BlizzardPlatform.Pick(rows, "Region", "kr", "BuildConfig", "CDNConfig");
        Assert.Equal("kr", pickedKr!["Region"]);
    }
}

public sealed class CacheGroupTests
{
    [Theory]
    [InlineData("epicgames", "download.epicgames.com", "/Builds/Org/o-abc/123/default/ChunksV4/07/AB_CD.chunk", "/Builds/Org/o-abc/123/default")]
    [InlineData("epicgames", "download.epicgames.com", "/Builds/Org/o-abc/123/default/xyz.manifest", "/Builds/Org/o-abc/123/default")]
    [InlineData("epicgames", "download.epicgames.com", "/launcher/installer.msi", "download.epicgames.com")]
    [InlineData("blizzard", "level3.blizzard.com", "/tpr/wow/data/ab/cd/abcd", "/tpr/wow")]
    [InlineData("blizzard", "level3.blizzard.com", "/other/file", "level3.blizzard.com")]
    [InlineData("steam", "x", "/depot/440/chunk/abc", "440")]
    public void Objects_are_grouped_by_build_or_product(string service, string host, string uri, string group) =>
        Assert.Equal(group, CacheGroups.Of(service, host, uri));
}

public sealed class RegroupMigrationTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    [Fact]
    public void Existing_epic_and_blizzard_objects_get_the_same_groups_as_new_ones()
    {
        _ = _app.CreateClient();
        var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Gamestash.Data.Db>(_app.Services);
        (string Service, string Host, string Uri)[] rows =
        [
            ("epicgames", "download.epicgames.com", "/Builds/Org/o-abc/123/default/ChunksV4/07/AB_CD.chunk"),
            ("epicgames", "download.epicgames.com", "/Builds/Org/o-abc/123/default/xyz.manifest"),
            ("epicgames", "download.epicgames.com", "/x.manifest"),
            ("epicgames", "download.epicgames.com", "/launcher/installer.msi"),
            ("blizzard", "level3.blizzard.com", "/tpr/wow/data/ab/cd/abcd"),
            ("blizzard", "level3.blizzard.com", "/tpr/"),
            ("blizzard", "level3.blizzard.com", "/other/file"),
        ];
        using var c = db.Open();
        foreach (var r in rows)
            Dapper.SqlMapper.Execute(c, "INSERT INTO cache_objects (ident, uri, service, host, grp, created_at, last_access) VALUES (@Service, @Uri, @Service, @Host, @Host, 0, 0)", new { r.Service, r.Host, r.Uri });
        Dapper.SqlMapper.Execute(c, Gamestash.Data.Migrations.Core.Single(m => m.Id == "core-004").Sql);
        foreach (var r in rows)
            Assert.Equal(CacheGroups.Of(r.Service, r.Host, r.Uri),
                Dapper.SqlMapper.ExecuteScalar<string>(c, "SELECT grp FROM cache_objects WHERE uri = @Uri", new { r.Uri }));
    }
}
