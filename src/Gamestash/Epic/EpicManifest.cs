using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Gamestash.Epic;

/// <summary>One chunk file on Epic's CDN.</summary>
/// <param name="FileSize">size of the .chunk file as downloaded</param>
public sealed record EpicChunk(string Guid, ulong Hash, byte Group, long FileSize)
{
    /// <summary>Path below the build folder, as the launcher requests it.</summary>
    public string PathIn(string dir) => $"{dir}/{Group:D2}/{Hash:X16}_{Guid}.chunk";
}

/// <summary>A file of the game: its install tags (optional parts) and the chunks it is made of.</summary>
public sealed record EpicFile(string Name, IReadOnlyList<string> Tags, IReadOnlyList<string> Chunks, long Size);

/// <summary>
/// An Epic build manifest, reduced to what a cache needs: which chunks exist, which files use them, and
/// the folder the chunks are in. Reads the binary format (header magic 0x44BEC00C, zlib body) and the
/// older JSON one, following legendary's reading of both.
/// </summary>
public sealed record EpicManifest(string AppName, string BuildVersion, int FeatureLevel, IReadOnlyDictionary<string, EpicChunk> Chunks, IReadOnlyList<EpicFile> Files)
{
    private const uint Magic = 0x44BEC00C;

    /// <summary>The chunk folder name for the manifest's feature level.</summary>
    public string ChunkDir => FeatureLevel >= 15 ? "ChunksV4" : FeatureLevel >= 6 ? "ChunksV3" : FeatureLevel >= 3 ? "ChunksV2" : "Chunks";

    /// <summary>Every install tag used, with the size of the files that carry it.</summary>
    public IReadOnlyDictionary<string, long> TagSizes() =>
        Files.SelectMany(f => f.Tags.Select(t => (Tag: t, f.Size))).GroupBy(x => x.Tag).ToDictionary(g => g.Key, g => g.Sum(x => x.Size));

    /// <summary>The chunks a PC downloads with these optional parts (files without a tag always count).</summary>
    public IEnumerable<EpicChunk> ChunksFor(IReadOnlySet<string>? tags)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in Files)
        {
            if (f.Tags.Count > 0 && tags is not null && !f.Tags.Any(tags.Contains)) continue;
            foreach (var g in f.Chunks)
                if (seen.Add(g) && Chunks.TryGetValue(g, out var c)) yield return c;
        }
    }

    public static EpicManifest Parse(byte[] data)
    {
        if (data.Length > 0 && data[0] == (byte)'{') return ParseJson(data);
        if (data.Length < 41 || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic) throw new InvalidDataException("not an Epic manifest");
        var rawHeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        if (rawHeaderSize < 41 || rawHeaderSize > data.Length) throw new InvalidDataException("Epic manifest header out of bounds");
        var headerSize = (int)rawHeaderSize;
        var storedAs = data[36];
        var body = data.AsSpan(headerSize).ToArray();
        if ((storedAs & 1) != 0)
        {
            using var z = new ZLibStream(new MemoryStream(body), CompressionMode.Decompress);
            using var ms = new MemoryStream();
            z.CopyTo(ms);
            body = ms.ToArray();
        }
        return ParseBody(body);
    }

    private static EpicManifest ParseBody(byte[] body)
    {
        var r = new Reader(body);
        // meta
        var metaSize = r.Count();
        var dataVersion = r.U8();
        var featureLevel = (int)r.U32();
        r.U8(); // is file data
        r.U32(); // app id
        var appName = r.FString();
        var build = r.FString();
        r.Seek(metaSize);
        _ = dataVersion;

        // chunk data list: arrays of each field in turn
        var cdlStart = r.Pos;
        var cdlSize = r.Count();
        r.U8();
        var count = r.Count(maxItems: body.Length / 53);
        var guids = new string[count];
        var hashes = new ulong[count];
        var groups = new byte[count];
        var sizes = new long[count];
        for (var i = 0; i < count; i++) guids[i] = r.Guid();
        for (var i = 0; i < count; i++) hashes[i] = r.U64();
        r.Skip((long)count * 20); // sha1
        for (var i = 0; i < count; i++) groups[i] = r.U8();
        r.Skip((long)count * 4); // window size (uncompressed)
        for (var i = 0; i < count; i++) sizes[i] = (long)r.U64();
        r.Seek((long)cdlStart + cdlSize);
        var chunks = new Dictionary<string, EpicChunk>(count, StringComparer.Ordinal);
        for (var i = 0; i < count; i++) chunks[guids[i]] = new EpicChunk(guids[i], hashes[i], groups[i], sizes[i]);

        // file manifest list
        r.U32(); // size
        r.U8(); // version
        var files = r.Count(maxItems: body.Length / 21);
        var names = new string[files];
        for (var i = 0; i < files; i++) names[i] = r.FString();
        for (var i = 0; i < files; i++) r.FString(); // symlink target
        r.Skip((long)files * 20); // sha1
        r.Skip(files); // flags
        var tags = new List<string>[files];
        for (var i = 0; i < files; i++)
        {
            var n = r.Count(maxItems: body.Length / 4);
            tags[i] = new List<string>(n);
            for (var j = 0; j < n; j++) tags[i].Add(r.FString());
        }
        var list = new List<EpicFile>(files);
        for (var i = 0; i < files; i++)
        {
            var n = r.Count(maxItems: body.Length / 28);
            var parts = new List<string>(n);
            long size = 0;
            for (var j = 0; j < n; j++)
            {
                var start = r.Pos;
                var partSize = r.Count();
                parts.Add(r.Guid());
                r.U32(); // offset in the chunk
                size += r.U32();
                r.Seek((long)start + partSize);
            }
            list.Add(new EpicFile(names[i], tags[i], parts, size));
        }
        return new EpicManifest(appName, build, featureLevel, chunks, list);
    }

    // ---------------------------------------------------------------- the older JSON format
    private static EpicManifest ParseJson(byte[] data)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            var level = (int)Blob(root.GetProperty("ManifestFileVersion").GetString()!);
            var hashes = root.GetProperty("ChunkHashList");
            var groups = root.TryGetProperty("DataGroupList", out var dg) ? dg : default;
            var sizes = root.TryGetProperty("ChunkFilesizeList", out var cs) && cs.ValueKind == JsonValueKind.Object ? cs : default;
            var chunks = new Dictionary<string, EpicChunk>(StringComparer.Ordinal);
            foreach (var h in hashes.EnumerateObject())
            {
                var guid = h.Name.ToUpperInvariant();
                var group = groups.ValueKind == JsonValueKind.Object && groups.TryGetProperty(h.Name, out var gv) ? (byte)Blob(gv.GetString()!) : GroupOf(guid);
                var size = sizes.ValueKind == JsonValueKind.Object && sizes.TryGetProperty(h.Name, out var sv) ? (long)Blob(sv.GetString()!) : 0;
                chunks[guid] = new EpicChunk(guid, Blob(h.Value.GetString()!), group, size);
            }
            var files = new List<EpicFile>();
            foreach (var f in root.GetProperty("FileManifestList").EnumerateArray())
            {
                var parts = new List<string>();
                long size = 0;
                foreach (var p in f.GetProperty("FileChunkParts").EnumerateArray())
                {
                    parts.Add(p.GetProperty("Guid").GetString()!.ToUpperInvariant());
                    size += (long)Blob(p.GetProperty("Size").GetString()!);
                }
                var tags = f.TryGetProperty("InstallTags", out var t) ? t.EnumerateArray().Select(x => x.GetString()!).ToList() : [];
                files.Add(new EpicFile(f.GetProperty("Filename").GetString()!, tags, parts, size));
            }
            return new EpicManifest(
                root.TryGetProperty("AppNameString", out var an) ? an.GetString() ?? "" : "",
                root.TryGetProperty("BuildVersionString", out var bv) ? bv.GetString() ?? "" : "",
                level, chunks, files);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or ArgumentOutOfRangeException or NullReferenceException)
        {
            throw new InvalidDataException("invalid Epic JSON manifest", e);
        }
    }

    /// <summary>Epic's "blob" numbers: one byte per three decimal digits, least significant first.</summary>
    internal static ulong Blob(string s)
    {
        ulong n = 0;
        var shift = 0;
        for (var i = 0; i + 3 <= s.Length && shift < 64; i += 3, shift += 8) n |= ulong.Parse(s.AsSpan(i, 3)) << shift;
        return n;
    }

    private static readonly uint[] UnrealCrcTable = BuildUnrealCrcTable();

    private static uint[] BuildUnrealCrcTable()
    {
        const uint poly = 0x04C11DB7u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i << 24;
            for (var j = 0; j < 8; j++)
                c = (c & 0x80000000u) != 0 ? (c << 1) ^ poly : (c << 1);
            table[i] = c;
        }
        return table;
    }

    /// <summary>Unreal Engine's non-reflected CRC-32 (<c>FCrc::MemCrc_DEPRECATED</c>).</summary>
    internal static uint MemCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = (crc << 8) ^ UnrealCrcTable[((crc >> 24) ^ b) & 0xFF];
        return ~crc;
    }

    /// <summary>Old manifests have no group numbers: Unreal's CRC-32 of the GUID (four little-endian ints), mod 100.</summary>
    internal static byte GroupOf(string guid)
    {
        Span<byte> raw = stackalloc byte[16];
        for (var i = 0; i < 4; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(raw[(i * 4)..], Convert.ToUInt32(guid.Substring(i * 8, 8), 16));
        return (byte)(MemCrc32(raw) % 100);
    }

    private sealed class Reader(byte[] data)
    {
        public int Pos;

        public void Seek(long pos)
        {
            if (pos < 0 || pos > data.Length) throw new InvalidDataException("Epic manifest seek out of bounds");
            Pos = (int)pos;
        }

        public void Skip(long bytes)
        {
            if (bytes < 0 || Pos + bytes > data.Length) throw new InvalidDataException("Epic manifest truncated");
            Pos = (int)(Pos + bytes);
        }

        public int Count(int maxItems = int.MaxValue)
        {
            var v = U32();
            if (v > (uint)Math.Min(maxItems, data.Length)) throw new InvalidDataException("Epic manifest count out of bounds");
            return (int)v;
        }

        public byte U8()
        {
            if (Pos >= data.Length) throw new InvalidDataException("Epic manifest truncated");
            return data[Pos++];
        }

        public uint U32()
        {
            if (Pos + 4 > data.Length) throw new InvalidDataException("Epic manifest truncated");
            var v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(Pos, 4));
            Pos += 4;
            return v;
        }

        public ulong U64()
        {
            if (Pos + 8 > data.Length) throw new InvalidDataException("Epic manifest truncated");
            var v = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(Pos, 8));
            Pos += 8;
            return v;
        }

        /// <summary>Four little-endian ints written as 32 hex digits, as in chunk file names.</summary>
        public string Guid() => $"{U32():X8}{U32():X8}{U32():X8}{U32():X8}";

        /// <summary>Unreal's FString: length with terminator; negative means UTF-16.</summary>
        public string FString()
        {
            var len = (int)U32();
            if (len == 0) return "";
            if (len == int.MinValue) throw new InvalidDataException("Epic manifest invalid string length");
            string s;
            if (len < 0)
            {
                var bytes = -(long)len * 2;
                if (bytes < 2 || Pos + bytes > data.Length) throw new InvalidDataException("Epic manifest string truncated");
                s = Encoding.Unicode.GetString(data, Pos, (int)bytes - 2);
                Pos += (int)bytes;
            }
            else
            {
                if ((long)Pos + len > data.Length) throw new InvalidDataException("Epic manifest string truncated");
                s = Encoding.ASCII.GetString(data, Pos, len - 1);
                Pos += len;
            }
            return s;
        }
    }
}
