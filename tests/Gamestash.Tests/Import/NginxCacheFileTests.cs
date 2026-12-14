using Gamestash.Import;

namespace Gamestash.Tests.Import;

public sealed class NginxCacheFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gamestash-tests", "nginx-" + Guid.NewGuid().ToString("N"));
    private const string Chunk = "/depot/228990/chunk/7e1b2c3d4e5f60718293a4b5c6d7e8f901234567";

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static byte[] Data(long from, long count) => FakeCdn.Content(from, count);

    [Fact]
    public void A_steam_slice_is_read_with_its_position_and_the_whole_size()
    {
        const long total = 2 * NginxFixture.Slice + 4321;
        var path = NginxFixture.WriteSlice(_root, "steam", Chunk, total, 1, Data);
        var p = NginxCacheFile.Parse(path);
        var e = Assert.IsType<NginxCacheEntry>(p.Entry);
        Assert.Equal("steam", e.Ident);
        Assert.Equal(Chunk, e.Uri);
        Assert.Equal(1, e.Index);
        Assert.Equal(NginxFixture.Slice, e.Size);
        Assert.Equal(total, e.Total);
        Assert.Equal(NginxFixture.BodyStart(path), e.DataOffset);
        Assert.Equal("application/x-steam-chunk", e.ContentType);
        Assert.Equal("Sat, 31 Oct 2026 09:00:00 GMT", e.LastModified);
        Assert.Null(e.ContentEncoding);
        // the body really starts there
        using var f = File.OpenRead(path);
        f.Position = e.DataOffset;
        var first = new byte[16];
        f.ReadExactly(first);
        Assert.Equal(Data(NginxFixture.Slice, 16), first);
    }

    [Fact]
    public void The_last_slice_may_be_short()
    {
        const long total = 2 * NginxFixture.Slice + 4321;
        var e = NginxCacheFile.Parse(NginxFixture.WriteSlice(_root, "blizzard", "/tpr/wow/data/ab/cd/abcd", total, 2, Data)).Entry!;
        Assert.Equal(2, e.Index);
        Assert.Equal(4321, e.Size);
    }

    [Fact]
    public void A_small_file_answered_whole_is_slice_zero()
    {
        var path = NginxFixture.WriteSlice(_root, "epicgames", "/Builds/x/manifest", 5000, 0, Data, new() { Status = 200 });
        var e = NginxCacheFile.Parse(path).Entry!;
        Assert.Equal(0, e.Index);
        Assert.Equal(5000, e.Total);
        // an old config without $slice_range in the key
        var old = NginxFixture.Write(_root, "eu.cdn.blizzard.com/small.bin", 200, ["Content-Length: 300"], Data(0, 300));
        Assert.Equal(300, NginxCacheFile.Parse(old).Entry!.Total);
        Assert.Equal("eu.cdn.blizzard.com", NginxCacheFile.Parse(old).Entry!.Ident);
    }

    [Fact]
    public void A_whole_answer_larger_than_a_slice_is_skipped()
    {
        var path = NginxFixture.Write(_root, "steam/depot/1/chunk/big", 200, [$"Content-Length: {NginxFixture.Slice + 1}"], Data(0, NginxFixture.Slice + 1));
        Assert.Equal(SkipReason.Slice, NginxCacheFile.Parse(path).Reason);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("crc")]
    [InlineData("name")]
    [InlineData("cut")]
    [InlineData("bodystart")]
    [InlineData("status")]
    [InlineData("range")]
    public void Files_that_dont_add_up_are_skipped(string what)
    {
        const long total = 3 * NginxFixture.Slice;
        NginxFixture.Options o = what switch
        {
            "version" => new() { Version = 4 },
            "crc" => new() { Crc = 12345 },
            "name" => new() { Name = new string('a', 32) },
            "cut" => new() { CutBody = 100 },
            "bodystart" => new() { BodyStartDelta = -2 },
            "status" => new() { Status = 302 },
            _ => new() { ContentRange = $"bytes 0-{NginxFixture.Slice - 1}/{total}" }, // says slice 0, key says slice 1
        };
        var path = NginxFixture.WriteSlice(_root, "steam", Chunk, total, 1, Data, o);
        var p = NginxCacheFile.Parse(path);
        Assert.Null(p.Entry);
        var expected = what switch
        {
            "version" or "bodystart" => SkipReason.Header,
            "crc" or "name" => SkipReason.Key,
            "cut" => SkipReason.Length,
            "status" => SkipReason.Status,
            _ => SkipReason.Slice,
        };
        Assert.Equal(expected, p.Reason);
    }

    [Fact]
    public void Another_slice_size_is_recognised()
    {
        // LanCache with CACHE_SLICE_SIZE=4m: the key asks for 4 MiB
        var path = NginxFixture.Write(_root, "steam/depot/1/chunk/x" + $"bytes=0-{4 * NginxFixture.Slice - 1}", 206,
            [$"Content-Range: bytes 0-99/100", "Content-Length: 100"], Data(0, 100));
        Assert.Equal(SkipReason.Slice, NginxCacheFile.Parse(path).Reason);
    }

    [Fact]
    public void Temporary_and_foreign_files_are_told_apart_by_name()
    {
        Assert.Equal(SkipReason.Temp, NginxCacheFile.ByName("0123456789abcdef0123456789abcdef.0000000042"));
        Assert.Equal(SkipReason.Foreign, NginxCacheFile.ByName("access.log"));
        Assert.Null(NginxCacheFile.ByName("0123456789abcdef0123456789abcdef"));
        Directory.CreateDirectory(_root);
        var junk = Path.Combine(_root, "0123456789abcdef0123456789abcdef");
        File.WriteAllText(junk, "not a cache file");
        Assert.Equal(SkipReason.Header, NginxCacheFile.Parse(junk).Reason);
    }

    [Fact]
    public void The_checksum_is_nginx_crc32()
    {
        // ngx_crc32 is the usual IEEE CRC-32
        Assert.Equal(0xCBF43926u, NginxCacheFile.Crc32("123456789"u8));
    }

    [Fact]
    public void Decoded_nginx_uri_is_percent_encoded_consistently_with_cache_proxy()
    {
        var decoded = "/Builds/My Game/patch_(1.0)+café#1?v=2.bin";
        var path = NginxFixture.WriteSlice(_root, "epicgames", decoded, 5000, 0, Data, new() { Status = 200 });
        var e = NginxCacheFile.Parse(path).Entry!;
        Assert.Equal("/Builds/My%20Game/patch_(1.0)+caf%C3%A9%231%3Fv=2.bin", e.Uri);
    }
}
