using System.Buffers.Binary;
using System.Text;

namespace Gamestash.Riot;

/// <summary>A piece of a file, stored compressed inside a bundle.</summary>
public readonly record struct RmanChunk(ulong Id, uint CompressedSize, uint UncompressedSize);

/// <summary>A bundle on the CDN: its chunks one after the other, in this order.</summary>
public sealed record RmanBundle(ulong Id, RmanChunk[] Chunks);

/// <summary>A language a file can be for ("de_DE"); files name theirs as bit <c>Id - 1</c> of their flags.</summary>
public sealed record RmanLanguage(byte Id, string Name);

/// <summary>A file of the install and the chunks it is made of.</summary>
public sealed record RmanFile(ulong Id, ulong DirectoryId, uint Size, string Name, ulong LanguageFlags, ulong[] ChunkIds);

/// <summary>
/// Riot's release manifest (RMAN): what one version of a product is made of. A 28-byte header, then a
/// zstd-compressed FlatBuffer with tables of bundles, languages and files. Only what is needed to work out
/// a download is read.
/// </summary>
public sealed class RmanManifest
{
    public required ulong Id { get; init; }
    public required IReadOnlyList<RmanBundle> Bundles { get; init; }
    public required IReadOnlyList<RmanLanguage> Languages { get; init; }
    public required IReadOnlyList<RmanFile> Files { get; init; }

    public static RmanManifest Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 28 || !data[..4].SequenceEqual("RMAN"u8)) throw new InvalidDataException("not a Riot manifest");
        if (data[4] != 2) throw new InvalidDataException($"Riot manifest version {data[4]} is unknown");
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        var id = BinaryPrimitives.ReadUInt64LittleEndian(data[16..]);
        var bodyLength = BinaryPrimitives.ReadUInt32LittleEndian(data[24..]);
        if (offset < 28 || (long)offset + length > data.Length || bodyLength > 1u << 30) throw new InvalidDataException("Riot manifest is cut short");

        var body = new byte[bodyLength];
        try
        {
            using var z = new ZstdSharp.Decompressor();
            if (z.Unwrap(data.Slice((int)offset, (int)length), body) != bodyLength) throw new InvalidDataException("Riot manifest body has the wrong size");
        }
        catch (ZstdSharp.ZstdException e)
        {
            throw new InvalidDataException("Riot manifest body could not be decompressed", e);
        }

        var fb = new FlatBuffer(body);
        var root = fb.Root();
        var bundles = fb.Tables(root, 0, t => new RmanBundle(fb.U64(t, 0), fb.Tables(t, 1, c => new RmanChunk(fb.U64(c, 0), fb.U32(c, 1), fb.U32(c, 2)))));
        var languages = fb.Tables(root, 1, t => new RmanLanguage(fb.U8(t, 0), fb.String(t, 1)));
        var files = fb.Tables(root, 2, t => new RmanFile(fb.U64(t, 0), fb.U64(t, 1), fb.U32(t, 2), fb.String(t, 3), fb.U64(t, 4), fb.U64s(t, 7)));
        return new RmanManifest { Id = id, Bundles = bundles, Languages = languages, Files = files };
    }

    /// <summary>The flag bit of a language.</summary>
    public static ulong FlagOf(RmanLanguage l) => l.Id is >= 1 and <= 64 ? 1UL << (l.Id - 1) : 0;

    /// <summary>
    /// Minimal FlatBuffers reader: a table starts with a signed offset back to its vtable, the vtable lists
    /// where each field lies in the table (0: not set), and references are unsigned offsets from where they
    /// are stored.
    /// </summary>
    private readonly struct FlatBuffer(byte[] buf)
    {
        public int Root() => Ref(0);

        private int Ref(int at)
        {
            var rel = BinaryPrimitives.ReadUInt32LittleEndian(Span(at, 4));
            var target = (long)at + rel;
            if (target > buf.Length) throw new InvalidDataException("Riot manifest points outside itself");
            return (int)target;
        }

        private ReadOnlySpan<byte> Span(int at, int length) =>
            at >= 0 && length >= 0 && (long)at + length <= buf.Length ? buf.AsSpan(at, length) : throw new InvalidDataException("Riot manifest points outside itself");

        /// <summary>Where a field of a table is, or -1 if it isn't set.</summary>
        private int Field(int table, int index)
        {
            var vtable = table - BinaryPrimitives.ReadInt32LittleEndian(Span(table, 4));
            var vsize = BinaryPrimitives.ReadUInt16LittleEndian(Span(vtable, 2));
            var slot = 4 + 2 * index;
            if (slot + 2 > vsize) return -1;
            var off = BinaryPrimitives.ReadUInt16LittleEndian(Span(vtable + slot, 2));
            return off == 0 ? -1 : table + off;
        }

        public byte U8(int table, int index) => Field(table, index) is var at and >= 0 ? Span(at, 1)[0] : (byte)0;

        public uint U32(int table, int index) => Field(table, index) is var at and >= 0 ? BinaryPrimitives.ReadUInt32LittleEndian(Span(at, 4)) : 0;

        public ulong U64(int table, int index) => Field(table, index) is var at and >= 0 ? BinaryPrimitives.ReadUInt64LittleEndian(Span(at, 8)) : 0;

        public string String(int table, int index)
        {
            if (Field(table, index) is not (var at and >= 0)) return "";
            var s = Ref(at);
            var rawLen = BinaryPrimitives.ReadUInt32LittleEndian(Span(s, 4));
            if (rawLen > buf.Length) throw new InvalidDataException("Riot manifest string out of bounds");
            return Encoding.UTF8.GetString(Span(s + 4, (int)rawLen));
        }

        private (int Start, int Count) Vector(int table, int index)
        {
            if (Field(table, index) is not (var at and >= 0)) return (0, 0);
            var v = Ref(at);
            var rawCount = BinaryPrimitives.ReadUInt32LittleEndian(Span(v, 4));
            if (rawCount > (uint)buf.Length) throw new InvalidDataException("Riot manifest has a broken list");
            return (v + 4, (int)rawCount);
        }

        public ulong[] U64s(int table, int index)
        {
            var (start, count) = Vector(table, index);
            if ((long)count * 8 > buf.Length - start) throw new InvalidDataException("Riot manifest points outside itself");
            var span = Span(start, count * 8);
            var list = new ulong[count];
            for (var i = 0; i < count; i++) list[i] = BinaryPrimitives.ReadUInt64LittleEndian(span[(i * 8)..]);
            return list;
        }

        public T[] Tables<T>(int table, int index, Func<int, T> read)
        {
            var (start, count) = Vector(table, index);
            if ((long)count * 4 > buf.Length - start) throw new InvalidDataException("Riot manifest points outside itself");
            var list = new T[count];
            for (var i = 0; i < count; i++) list[i] = read(Ref(start + i * 4));
            return list;
        }
    }
}
