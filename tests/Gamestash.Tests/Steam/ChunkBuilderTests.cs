using System.Security.Cryptography;
using Gamestash.Steam;
using SteamKit2;

namespace Gamestash.Tests.Steam;

public sealed class ChunkBuilderTests
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    /// <summary>Something like game data: repeated text with noise in between.</summary>
    private static byte[] Data(int size, int seed)
    {
        var r = new Random(seed);
        var b = new byte[size];
        for (var i = 0; i < size; i++) b[i] = i % 7 == 0 ? (byte)r.Next(256) : (byte)"Gamestash keeps games "[i % 22];
        return b;
    }

    private static DepotManifest.ChunkData Info(byte[] data, uint compressed) =>
        new(SHA1.HashData(data), SteamKit2.CDN.DepotChunk.AdlerHash(data), 0, compressed, (uint)data.Length);

    /// <summary>The length the CDN reports for a packed size: IV plus CBC with PKCS7.</summary>
    private static uint Wire(int packed) => (uint)(16 + (packed / 16 + 1) * 16);

    [Theory]
    [InlineData(ChunkFormat.Lzma, 0)]
    [InlineData(ChunkFormat.Lzma, 9)]
    [InlineData(ChunkFormat.Lzma, 5000)]
    [InlineData(ChunkFormat.Zstd, 0)]
    [InlineData(ChunkFormat.Zstd, 3)]
    [InlineData(ChunkFormat.Zstd, 5000)]
    public void Rebuilt_chunks_unpack_with_steamkit_and_are_as_long_as_the_cdn_ones(ChunkFormat format, int valveLarger)
    {
        var data = Data(1 << 20, 7);
        var t = new ChunkTemplate(format, [1, 2, 3, 4], null);
        var ours = ChunkBuilder.Packed(data, t)!.Length;
        var info = Info(data, Wire(ours + valveLarger));

        var chunk = ChunkBuilder.Build(data, info, t, Key, out var why);

        Assert.Equal(BuildFailure.None, why);
        Assert.Equal((int)info.CompressedLength, chunk!.Length);
        var back = new byte[data.Length];
        Assert.Equal(data.Length, SteamKit2.CDN.DepotChunk.Process(info, chunk, back, Key));
        Assert.Equal(data, back);
        // and the depot's packing is recognised from it
        Assert.Equal(format, ChunkBuilder.TemplateOf(chunk, Key, null)!.Format);
    }

    [Theory]
    [InlineData(ChunkFormat.Lzma)]
    [InlineData(ChunkFormat.Zstd)]
    public void A_chunk_steam_packed_tighter_is_given_up(ChunkFormat format)
    {
        var data = Data(1 << 20, 8);
        var t = new ChunkTemplate(format, [0, 0, 0, 0], null);
        var ours = ChunkBuilder.Packed(data, t)!.Length;
        Assert.Null(ChunkBuilder.Build(data, Info(data, Wire(ours - 200)), t, Key, out var why));
        Assert.Equal(BuildFailure.TooLarge, why);
    }

    [Fact]
    public void Random_data_that_doesnt_compress_still_fits()
    {
        var data = RandomNumberGenerator.GetBytes(300_000);
        var t = new ChunkTemplate(ChunkFormat.Lzma, [], null);
        var ours = ChunkBuilder.Packed(data, t)!.Length;
        var info = Info(data, Wire(ours));
        Assert.NotNull(ChunkBuilder.Build(data, info, t, Key, out _));
    }
}
