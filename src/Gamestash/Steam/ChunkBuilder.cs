extern alias lzma;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Security.Cryptography;
using LzmaEncoder = lzma::SevenZip.Compression.LZMA.Encoder;
using LzmaProp = lzma::SevenZip.CoderPropID;

namespace Gamestash.Steam;

public enum ChunkFormat { Lzma, Zstd, Zip }

/// <summary>How a depot's chunks are packed, learnt from one real chunk of it.</summary>
/// <param name="ZstdExtra">the four bytes before "zsv" in a Zstd chunk's footer (meaning unknown; copied)</param>
public sealed record ChunkTemplate(ChunkFormat Format, byte[] ZstdExtra, string? ContentType);

/// <summary>Why a chunk couldn't be rebuilt.</summary>
public enum BuildFailure { None, TooLarge, Invalid }

/// <summary>
/// Rebuilds a Steam depot chunk from the plain bytes on a PC: compressed (LZMA "VZa" or Zstd "VSZa", see
/// SteamKit's VZipUtil/VZstdUtil), encrypted with the depot key (AES-256: the IV encrypted with ECB, then
/// CBC with PKCS7) and exactly as long as the CDN's chunk, so a client that compares lengths sees no
/// difference. Clients tell the packing of each chunk by its first bytes, and one depot mixes both (CS2:
/// older chunks LZMA, newer Zstd), so the depot's usual packing is tried first, then the other one.
/// Valve's LZMA settings (lc=3) pack tighter than 7-Zip's C# encoder with the same settings; lc=4 with
/// fewer fast bytes beats Valve on almost every chunk. Every result is checked by unpacking it with
/// SteamKit's own <see cref="SteamKit2.CDN.DepotChunk.Process"/> before it is handed out.
/// </summary>
public static class ChunkBuilder
{
    /// <summary>The bytes a chunk decrypts to.</summary>
    public static byte[] Decrypt(ReadOnlySpan<byte> data, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        Span<byte> iv = stackalloc byte[16];
        aes.DecryptEcb(data[..16], iv, PaddingMode.None);
        return aes.DecryptCbc(data[16..], iv, PaddingMode.PKCS7);
    }

    /// <summary>The depot's packing, from one of its real chunks; null if it isn't one Gamestash can make.</summary>
    public static ChunkTemplate? TemplateOf(ReadOnlySpan<byte> encrypted, byte[] key, string? contentType)
    {
        byte[] plain;
        try
        {
            plain = Decrypt(encrypted, key);
        }
        catch (CryptographicException)
        {
            return null;
        }
        if (plain.AsSpan().StartsWith("VSZa"u8) && plain.Length >= 23) return new ChunkTemplate(ChunkFormat.Zstd, plain[^7..^3], contentType);
        if (plain.AsSpan().StartsWith("VZa"u8)) return new ChunkTemplate(ChunkFormat.Lzma, [], contentType);
        if (plain.AsSpan().StartsWith("PK\x03\x04"u8)) return new ChunkTemplate(ChunkFormat.Zip, [], contentType);
        return null;
    }

    /// <summary>Per-worker reusable Zstd compressor contexts (avoids re-allocating ~20 MB context per chunk).</summary>
    public sealed class ZstdPackers : IDisposable
    {
        private readonly Dictionary<int, ZstdSharp.Compressor> _byLevel = new();

        public ZstdSharp.Compressor Get(int level) =>
            _byLevel.TryGetValue(level, out var c) ? c : _byLevel[level] = new ZstdSharp.Compressor(level);

        public void Dispose()
        {
            foreach (var c in _byLevel.Values) c.Dispose();
            _byLevel.Clear();
        }
    }

    /// <summary>
    /// The chunk as the CDN would send it, or null with the reason. <paramref name="data"/> must already be
    /// checked against the chunk id (SHA-1).
    /// </summary>
    public static byte[]? Build(ReadOnlySpan<byte> data, SteamKit2.DepotManifest.ChunkData info, ChunkTemplate t, byte[] key, out BuildFailure why) =>
        Build(data, info, t, key, out why, null);

    public static byte[]? Build(ReadOnlySpan<byte> data, SteamKit2.DepotManifest.ChunkData info, ChunkTemplate t, byte[] key, out BuildFailure why, ZstdPackers? zstd)
    {
        why = BuildFailure.None;
        var target = (int)info.CompressedLength;
        // AES-CBC with PKCS7 adds 1 to 16 bytes, the IV takes 16: the packed chunk must be this long
        var max = target - 17;
        var min = target - 32;
        if (target % 16 != 0 || min < 0)
        {
            why = BuildFailure.Invalid;
            return null;
        }
        // the depot's own packing first; ZIP (very old depots) can't be made, LZMA and Zstd are read everywhere
        var packed = t.Format == ChunkFormat.Zstd
            ? PackZstd(data, t.ZstdExtra, min, max, zstd) ?? PackLzma(data, min, max)
            : PackLzma(data, min, max) ?? PackZstd(data, t.ZstdExtra, min, max, zstd);
        if (packed is null)
        {
            why = BuildFailure.TooLarge;
            return null;
        }
        var chunk = Encrypt(packed, key);
        if (chunk.Length != target)
        {
            why = BuildFailure.Invalid;
            return null;
        }
        // unpack it exactly like SteamKit does: only what passes is used
        try
        {
            var check = new byte[info.UncompressedLength];
            var n = SteamKit2.CDN.DepotChunk.Process(info, chunk, check, key);
            if (n != data.Length || !check.AsSpan(0, n).SequenceEqual(data)) throw new InvalidDataException("different bytes");
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or CryptographicException)
        {
            why = BuildFailure.Invalid;
            return null;
        }
        return chunk;
    }

    /// <summary>The packed chunk without any padding (for tests: how small Gamestash gets it).</summary>
    internal static byte[]? Packed(ReadOnlySpan<byte> data, ChunkTemplate t) => t.Format switch
    {
        ChunkFormat.Lzma => PackLzma(data, 0, int.MaxValue),
        ChunkFormat.Zstd => PackZstd(data, t.ZstdExtra, 0, int.MaxValue),
        _ => null,
    };

    private static byte[] Encrypt(byte[] plain, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var iv = RandomNumberGenerator.GetBytes(16);
        var head = aes.EncryptEcb(iv, PaddingMode.None);
        var body = aes.EncryptCbc(plain, iv, PaddingMode.PKCS7);
        return [.. head, .. body];
    }

    // ---------------------------------------------------------------- LZMA ("VZa")
    // tried in this order until one fits; measured on CS2's LZMA chunks, the first fits about 98 % of the
    // time. Valve always packs with lc=3 lp=0 pb=2; for data in 2- or 4-byte units (textures, meshes, audio)
    // literal position bits (lp) pack several percent tighter, which covers most of the rest.
    private static readonly (int FastBytes, int Lc, int Lp, int Pb)[] LzmaTries =
    [
        (32, 4, 0, 0), (64, 4, 0, 0), (32, 4, 0, 2), (128, 4, 0, 0), (32, 3, 0, 2), (273, 3, 0, 2),
        (128, 3, 1, 2), (32, 3, 0, 1), (128, 4, 0, 2), (32, 0, 1, 1), (32, 1, 2, 2), (273, 0, 2, 2),
    ];

    /// <summary>The LZMA properties (5 bytes) and stream of <paramref name="input"/>, appended to <paramref name="output"/>.</summary>
    internal static void EncodeLzma(byte[] input, Stream output, int fastBytes, int lc, int lp, int pb)
    {
        // the window only needs to span the chunk (Valve does the same): less memory for the decoder
        var dictionary = Math.Max(1 << 16, input.Length);
        var enc = new LzmaEncoder();
        enc.SetCoderProperties(
            [LzmaProp.DictionarySize, LzmaProp.PosStateBits, LzmaProp.LitContextBits, LzmaProp.LitPosBits, LzmaProp.Algorithm, LzmaProp.NumFastBytes, LzmaProp.MatchFinder, LzmaProp.EndMarker],
            [dictionary, pb, lc, lp, 2, fastBytes, "bt4", false]);
        enc.WriteCoderProperties(output);
        using var src = new MemoryStream(input);
        enc.Code(src, output, -1, -1, null);
    }

    private static byte[]? PackLzma(ReadOnlySpan<byte> data, int min, int max)
    {
        var crc = Crc32.HashToUInt32(data);
        var input = data.ToArray();
        foreach (var (fastBytes, lc, lp, pb) in LzmaTries)
        {
            using var ms = new MemoryStream(input.Length + 64);
            ms.Write("VZa"u8);
            WriteU32(ms, crc);
            EncodeLzma(input, ms, fastBytes, lc, lp, pb);
            var bodyLength = ms.Length;
            var total = bodyLength + 10;
            if (total > max) continue;
            // shorter than Valve's: the decoder stops after the size in the footer, padding before it is never read
            if (total < min) ms.Write(new byte[min - total]);
            WriteU32(ms, crc);
            WriteU32(ms, (uint)input.Length);
            ms.Write("zv"u8);
            return ms.ToArray();
        }
        return null;
    }

    // ---------------------------------------------------------------- Zstd ("VSZa")
    private static readonly int[] ZstdLevels = [19, 22];

    private static byte[]? PackZstd(ReadOnlySpan<byte> data, byte[] extra, int min, int max, ZstdPackers? zstd = null)
    {
        var crc = Crc32.HashToUInt32(data);
        foreach (var level in ZstdLevels)
        {
            ZstdSharp.Compressor? owned = null;
            try
            {
                var z = zstd is not null ? zstd.Get(level) : (owned = new ZstdSharp.Compressor(level));
                var frame = z.Wrap(data).ToArray();
            var total = 8 + frame.Length + 15;
            if (total > max) continue;
            using var ms = new MemoryStream(Math.Max(total, min) + 16);
            ms.Write("VSZa"u8);
            WriteU32(ms, crc);
            ms.Write(frame);
            if (total < min)
            {
                // a skippable frame (magic 0x184D2A50, length, bytes): every Zstd decoder steps over it
                var pad = Math.Max(min - total, 8);
                WriteU32(ms, 0x184D2A50);
                WriteU32(ms, (uint)(pad - 8));
                ms.Write(new byte[pad - 8]);
            }
            WriteU32(ms, crc);
            WriteU32(ms, (uint)data.Length);
            ms.Write(extra.Length == 4 ? extra : new byte[4]);
            ms.Write("zsv"u8);
            return ms.ToArray();
            }
            finally
            {
                owned?.Dispose();
            }
        }
        return null;
    }

    private static void WriteU32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }
}
