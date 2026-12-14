using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Gamestash.Blizzard;

// Blizzard's content system (TACT), as far as a cache needs it: which files and which byte ranges of
// the CDN archives a Battle.net client downloads for a fresh install. Formats as documented on
// wowdev.wiki (TACT, CDN file organization).

/// <summary>Pipe-separated tables of the version server: "Region!STRING:0|BuildConfig!HEX:16|…".</summary>
public static class Psv
{
    public static List<Dictionary<string, string>> Parse(string text)
    {
        var rows = new List<Dictionary<string, string>>();
        string[]? header = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim('\r', ' ');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var cells = line.Split('|');
            if (header is null)
            {
                header = cells.Select(c => c.Split('!')[0]).ToArray();
                continue;
            }
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < header.Length && i < cells.Length; i++) row[header[i]] = cells[i];
            rows.Add(row);
        }
        return rows;
    }
}

/// <summary>Build and CDN configs: "key = value value …" lines.</summary>
public sealed class TactConfig(Dictionary<string, string[]> values)
{
    public static TactConfig Parse(string text)
    {
        var map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var eq = line.IndexOf(" = ", StringComparison.Ordinal);
            if (eq < 0) continue;
            map[line[..eq].Trim()] = line[(eq + 3)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }
        return new TactConfig(map);
    }

    public IReadOnlyList<string> this[string key] => values.TryGetValue(key, out var v) ? v : [];

    public string? First(string key) => this[key] is { Count: > 0 } v ? v[0] : null;

    /// <summary>For "ckey ekey" pairs: the encoded key, which is what the CDN serves.</summary>
    public string? EKey(string key) => this[key] is { Count: >= 2 } v ? v[1] : null;

    /// <summary>For "csize esize": the encoded size.</summary>
    public long? ESize(string key) => this[key] is { Count: >= 2 } v && long.TryParse(v[1], out var n) ? n : null;
}

public static class Blte
{
    /// <summary>Decodes a BLTE-encoded file (plain and zlib blocks; other modes aren't used by manifests).</summary>
    public static byte[] Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 || !data[..4].SequenceEqual("BLTE"u8)) throw new InvalidDataException("not BLTE");
        var rawHeaderSize = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        int headerSize;
        var blocks = new List<(int Compressed, int Decompressed)>();
        if (rawHeaderSize > 0)
        {
            if (rawHeaderSize < 12 || rawHeaderSize > data.Length) throw new InvalidDataException("BLTE header out of bounds");
            headerSize = (int)rawHeaderSize;
            var count = (data[9] << 16) | (data[10] << 8) | data[11];
            if (12L + (long)count * 24 > headerSize) throw new InvalidDataException("BLTE block table truncated");
            for (var i = 0; i < count; i++)
            {
                var e = data.Slice(12 + i * 24, 24);
                var comp = BinaryPrimitives.ReadUInt32BigEndian(e);
                var decomp = BinaryPrimitives.ReadUInt32BigEndian(e[4..]);
                if (comp == 0 || comp > data.Length) throw new InvalidDataException("BLTE block size out of bounds");
                blocks.Add(((int)comp, (int)decomp));
            }
        }
        else
        {
            headerSize = 8;
            if (data.Length <= 8) throw new InvalidDataException("BLTE block missing");
            blocks.Add((data.Length - 8, -1));
        }
        using var output = new MemoryStream();
        var pos = headerSize;
        foreach (var (compressed, _) in blocks)
        {
            if (compressed < 1 || (long)pos + compressed > data.Length) throw new InvalidDataException("BLTE block truncated");
            var block = data.Slice(pos, compressed);
            pos += compressed;
            switch ((char)block[0])
            {
                case 'N':
                    output.Write(block[1..]);
                    break;
                case 'Z':
                    using (var z = new ZLibStream(new MemoryStream(block[1..].ToArray()), CompressionMode.Decompress))
                        z.CopyTo(output);
                    break;
                default:
                    throw new InvalidDataException($"BLTE block mode '{(char)block[0]}' not supported");
            }
        }
        return output.ToArray();
    }
}

/// <summary>A CDN archive index: where each encoded file is inside its archive.</summary>
public static class ArchiveIndex
{
    /// <summary>
    /// Calls <paramref name="found"/> for every entry whose key is in <paramref name="wanted"/>, with its
    /// offset and size in the archive.
    /// </summary>
    public static void Find(ReadOnlySpan<byte> data, IReadOnlySet<UInt128> wanted, Action<UInt128, long, long> found, int matchKeySize = 16) =>
        Find(data, wanted, (masked, _, offset, size) => found(masked, offset, size), matchKeySize);

    /// <summary>
    /// Calls <paramref name="found"/> for every entry whose key (masked to <paramref name="matchKeySize"/> upper bytes)
    /// is in <paramref name="wanted"/>, passing the masked key, full index key, offset, and size.
    /// </summary>
    public static void Find(ReadOnlySpan<byte> data, IReadOnlySet<UInt128> wanted, Action<UInt128, UInt128, long, long> found, int matchKeySize = 16)
    {
        if (data.Length < 14) throw new InvalidDataException("index too short");
        var checksumSize = DetectChecksumSize(data);
        var footerSize = checksumSize * 2 + 12;
        if (data.Length < footerSize) throw new InvalidDataException("index too short");
        var footer = data[^footerSize..];
        var f = footer[checksumSize..];
        if (f[0] != 1 || f[7] != checksumSize) throw new InvalidDataException("unknown index format");
        var blockSize = f[3] * 1024;
        var offsetBytes = f[4];
        var sizeBytes = f[5];
        var keySize = f[6];
        if (keySize is 0 or > 16 || blockSize == 0 || offsetBytes > 8 || sizeBytes > 8) throw new InvalidDataException("unknown index layout");
        var entrySize = keySize + sizeBytes + offsetBytes;
        var blocks = (data.Length - footerSize) / (blockSize + keySize + checksumSize);
        Span<byte> keyBuf = stackalloc byte[16];
        for (var b = 0; b < blocks; b++)
        {
            var block = data.Slice(b * blockSize, blockSize);
            for (var o = 0; o + entrySize <= block.Length; o += entrySize)
            {
                keyBuf.Clear();
                block.Slice(o, keySize).CopyTo(keyBuf);
                var fullKey = BinaryPrimitives.ReadUInt128BigEndian(keyBuf);
                if (fullKey == UInt128.Zero) break;
                var lookupKey = DownloadManifest.MaskKey(fullKey, matchKeySize);
                if (!wanted.Contains(lookupKey)) continue;
                var size = ReadBe(block.Slice(o + keySize, sizeBytes));
                var offset = ReadBe(block.Slice(o + keySize + sizeBytes, offsetBytes));
                found(lookupKey, fullKey, offset, size);
            }
        }
    }

    private static int DetectChecksumSize(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 28)
        {
            var f8 = data[^20..];
            if (f8[0] == 1 && f8[7] == 8 && f8[3] > 0 && f8[4] <= 8 && f8[5] <= 8 && f8[6] is > 0 and <= 16)
                return 8;
        }
        for (var cs = 1; cs <= 32; cs++)
        {
            var footerSize = cs * 2 + 12;
            if (data.Length < footerSize) break;
            var f = data[^(cs + 12)..];
            var blockSize = f[3] * 1024;
            var keySize = f[6];
            if (f[0] == 1 && f[1] == 0 && f[2] == 0 && f[7] == cs && blockSize > 0 && f[4] <= 8 && f[5] <= 8 && keySize is > 0 and <= 16
                && (data.Length - footerSize) % (blockSize + keySize + cs) == 0)
                return cs;
        }
        throw new InvalidDataException("unknown index format");
    }

    private static long ReadBe(ReadOnlySpan<byte> b)
    {
        long v = 0;
        foreach (var x in b) v = (v << 8) | x;
        return v;
    }
}

/// <summary>TACT encoding table: resolves truncated EKeys to full 16-byte EKeys from CKey-to-EKey pages.</summary>
public static class EncodingTable
{
    public static Dictionary<UInt128, UInt128> FindEKeys(ReadOnlySpan<byte> data, IReadOnlySet<UInt128> wantedMasked, int matchKeySize)
    {
        var result = new Dictionary<UInt128, UInt128>();
        if (wantedMasked.Count == 0 || data.Length < 22 || data[0] != 'E' || data[1] != 'N' || data[2] != 1)
            return result;
        var cKeySize = data[3];
        var eKeySize = data[4];
        var cPageSize = BinaryPrimitives.ReadUInt16BigEndian(data[5..]) * 1024;
        var cPageCount = BinaryPrimitives.ReadUInt32BigEndian(data[9..]);
        var eSpecSize = BinaryPrimitives.ReadUInt32BigEndian(data[18..]);
        if (cKeySize == 0 || eKeySize == 0 || eKeySize > 16 || cPageSize == 0) return result;
        var pagesStart = 22L + eSpecSize + (long)cPageCount * (cKeySize + 16);
        if (pagesStart < 0 || pagesStart > data.Length) return result;
        Span<byte> keyBuf = stackalloc byte[16];
        for (long p = 0; p < cPageCount; p++)
        {
            var pageStart = pagesStart + p * cPageSize;
            if (pageStart >= data.Length) break;
            var pageEnd = Math.Min(data.Length, pageStart + cPageSize);
            var pos = (int)pageStart;
            while (pos + 1 + 5 + cKeySize <= pageEnd)
            {
                var eKeyCount = data[pos++];
                if (eKeyCount == 0) break;
                pos += 5 + cKeySize;
                for (var k = 0; k < eKeyCount; k++)
                {
                    if (pos + eKeySize > pageEnd)
                    {
                        pos = (int)pageEnd;
                        break;
                    }
                    keyBuf.Clear();
                    data.Slice(pos, eKeySize).CopyTo(keyBuf);
                    pos += eKeySize;
                    var fullKey = BinaryPrimitives.ReadUInt128BigEndian(keyBuf);
                    var masked = DownloadManifest.MaskKey(fullKey, matchKeySize);
                    if (wantedMasked.Contains(masked))
                        result.TryAdd(masked, fullKey);
                }
            }
        }
        return result;
    }
}

/// <summary>One file a client may download, with the tags that say for which installs.</summary>
public readonly record struct DownloadEntry(UInt128 EKey, long Size);

public sealed record DownloadTag(string Name, int Type, byte[] Mask)
{
    public bool Has(int entry) => (Mask[entry >> 3] & (0x80 >> (entry & 7))) != 0;
}

/// <summary>The download manifest: every file of the build, and tags (platform, language …) per file.</summary>
public sealed record DownloadManifest(IReadOnlyList<DownloadEntry> Entries, IReadOnlyList<DownloadTag> Tags, byte KeySize = 16)
{
    /// <summary>
    /// What a group of tags is about. The type numbers differ between games (StarCraft uses 1 for
    /// languages, older docs say 3), so a group is recognised by the names of its tags.
    /// </summary>
    public enum Kind { Other, Platform, Architecture, Locale, Region, Alternate }

    private static readonly HashSet<string> Platforms = new(StringComparer.OrdinalIgnoreCase) { "Windows", "OSX", "Android", "iOS", "PS4", "PS5", "XboxOne", "XBSX", "Switch", "Web" };
    private static readonly HashSet<string> Architectures = new(StringComparer.OrdinalIgnoreCase) { "x86", "x86_32", "x86_64", "arm64" };
    private static readonly HashSet<string> Regions = new(StringComparer.Ordinal) { "US", "EU", "KR", "CN", "TW", "SG", "XX" };

    private static bool IsLocale(string n) => n.Length == 4 && char.IsAsciiLetterLower(n[0]) && char.IsAsciiLetterLower(n[1]) && char.IsAsciiLetterUpper(n[2]) && char.IsAsciiLetterUpper(n[3]);

    public static Kind KindOf(IEnumerable<string> names)
    {
        var list = names.ToList();
        if (list.Any(n => n.Equals("Alternate", StringComparison.OrdinalIgnoreCase))) return Kind.Alternate;
        if (list.Any(Platforms.Contains)) return Kind.Platform;
        if (list.Any(Architectures.Contains)) return Kind.Architecture;
        if (list.Count(IsLocale) * 2 > list.Count) return Kind.Locale;
        if (list.All(Regions.Contains)) return Kind.Region;
        return Kind.Other;
    }

    private Dictionary<Kind, List<DownloadTag>> ByKind() =>
        Tags.GroupBy(t => t.Type).Select(g => (Kind: KindOf(g.Select(t => t.Name)), Tags: g.ToList()))
            .Where(x => x.Kind != Kind.Other).GroupBy(x => x.Kind).ToDictionary(g => g.Key, g => g.SelectMany(x => x.Tags).ToList());

    internal static UInt128 MaskKey(UInt128 key, int keyBytes)
    {
        if (keyBytes >= 16) return key;
        if (keyBytes <= 0) return UInt128.Zero;
        var shift = (16 - keyBytes) * 8;
        return (key >> shift) << shift;
    }

    public static DownloadManifest Parse(ReadOnlySpan<byte> d)
    {
        if (d.Length < 11 || d[0] != 'D' || d[1] != 'L') throw new InvalidDataException("not a download manifest");
        var version = d[2];
        var keySize = d[3];
        if (keySize == 0) throw new InvalidDataException("download manifest invalid key size");
        var hasChecksum = d[4] != 0;
        var rawCount = BinaryPrimitives.ReadUInt32BigEndian(d[5..]);
        var tagCount = BinaryPrimitives.ReadUInt16BigEndian(d[9..]);
        var pos = 11;
        var flagBytes = 0;
        if (version >= 2)
        {
            if (pos >= d.Length) throw new InvalidDataException("download manifest truncated");
            flagBytes = d[pos++];
        }
        if (version >= 3)
        {
            if (pos + 4 > d.Length) throw new InvalidDataException("download manifest truncated");
            pos += 4;
        }
        var entryStride = (long)keySize + 5 + 1 + (hasChecksum ? 4 : 0) + flagBytes;
        if (rawCount > int.MaxValue || (long)pos + rawCount * entryStride > d.Length)
            throw new InvalidDataException("download manifest entries truncated");
        var count = (int)rawCount;
        var entries = new DownloadEntry[count];
        Span<byte> key = stackalloc byte[16];
        for (var i = 0; i < count; i++)
        {
            key.Clear();
            d.Slice(pos, Math.Min(keySize, (byte)16)).CopyTo(key);
            pos += keySize;
            long size = 0;
            for (var j = 0; j < 5; j++) size = (size << 8) | d[pos + j];
            pos += 5 + 1 + (hasChecksum ? 4 : 0) + flagBytes;
            entries[i] = new DownloadEntry(BinaryPrimitives.ReadUInt128BigEndian(key), size);
        }
        var maskLen = (int)(((long)count + 7) / 8);
        var tags = new List<DownloadTag>(tagCount);
        for (var t = 0; t < tagCount; t++)
        {
            var end = d[pos..].IndexOf((byte)0);
            if (end < 0) throw new InvalidDataException("download manifest tag name truncated");
            var name = Encoding.ASCII.GetString(d.Slice(pos, end));
            pos += end + 1;
            if ((long)pos + 2 + maskLen > d.Length) throw new InvalidDataException("download manifest tag truncated");
            var type = BinaryPrimitives.ReadUInt16BigEndian(d[pos..]);
            pos += 2;
            tags.Add(new DownloadTag(name, type, d.Slice(pos, maskLen).ToArray()));
            pos += maskLen;
        }
        return new DownloadManifest(entries, tags, Math.Min(keySize, (byte)16));
    }

    /// <summary>
    /// The files a Windows PC downloads with these languages: for every kind of tag that is filtered
    /// (platform, architecture, language, region), a file needs one of the chosen tags of that kind, or no
    /// tag of that kind at all. Alternate content (other regions' versions) is left out.
    /// </summary>
    public List<int> Select(IReadOnlyCollection<string> locales, string platform = "Windows", string arch = "x86_64", string region = "EU")
    {
        var chosen = new Dictionary<Kind, HashSet<string>>
        {
            [Kind.Platform] = new(StringComparer.OrdinalIgnoreCase) { platform },
            [Kind.Architecture] = new(StringComparer.OrdinalIgnoreCase) { arch },
            [Kind.Locale] = new(locales, StringComparer.OrdinalIgnoreCase),
            [Kind.Region] = new(StringComparer.OrdinalIgnoreCase) { region },
        };
        var byKind = ByKind();
        var result = new List<int>();
        for (var i = 0; i < Entries.Count; i++)
        {
            if (byKind.TryGetValue(Kind.Alternate, out var alt) && alt.Any(t => t.Has(i))) continue;
            var ok = true;
            foreach (var (kind, want) in chosen)
            {
                if (!byKind.TryGetValue(kind, out var tags) || !tags.Any(t => want.Contains(t.Name))) continue;
                var any = false;
                var match = false;
                foreach (var t in tags)
                {
                    if (!t.Has(i)) continue;
                    any = true;
                    if (want.Contains(t.Name))
                    {
                        match = true;
                        break;
                    }
                }
                if (any && !match)
                {
                    ok = false;
                    break;
                }
            }
            if (ok) result.Add(i);
        }
        return result;
    }

    /// <summary>Languages in this build, with the size of the files that belong to that language only.</summary>
    public List<(string Locale, long Size)> Locales()
    {
        var locales = ByKind().GetValueOrDefault(Kind.Locale) ?? [];
        var list = new List<(string, long)>();
        foreach (var l in locales.Where(l => IsLocale(l.Name)))
        {
            long size = 0;
            for (var i = 0; i < Entries.Count; i++)
                if (l.Has(i) && !locales.All(o => o.Has(i))) size += Entries[i].Size;
            list.Add((l.Name, size));
        }
        return list;
    }
}
