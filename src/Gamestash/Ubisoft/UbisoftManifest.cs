using System.IO.Compression;

namespace Gamestash.Ubisoft;

/// <summary>A piece of a file as it lies on the CDN: named after its SHA-1.</summary>
public readonly record struct UbiSlice(byte[] Sha1, uint DownloadSize);

public sealed record UbiFile(string Name, ulong Size, IReadOnlyList<UbiSlice> Slices);

/// <summary>
/// A group of files: everything for one language, or optional content, or what every install needs.
/// <paramref name="UplayIds"/>: the products (DLC) it belongs to; empty for the game itself.
/// </summary>
public sealed record UbiChunk(uint Id, bool Optional, string Language, IReadOnlyList<UbiFile> Files, IReadOnlyList<uint> UplayIds);

/// <summary>
/// A Ubisoft Connect download manifest: a 356-byte header (sizes and a signature), then a zlib-compressed
/// protobuf with the chunks, their files and each file's slices. Slices are separate files on the CDN.
/// </summary>
public sealed class UbisoftManifest
{
    private const int HeaderSize = 356;
    private const int MaxBody = 1 << 30;

    public required uint Version { get; init; }
    public required string? GameVersion { get; init; }
    public required IReadOnlyList<string> Languages { get; init; }
    public required IReadOnlyList<UbiChunk> Chunks { get; init; }

    public static UbisoftManifest Parse(byte[] data)
    {
        if (data.Length <= HeaderSize) throw new InvalidDataException("Ubisoft manifest is too short");
        byte[] body;
        using (var z = new ZLibStream(new MemoryStream(data, HeaderSize, data.Length - HeaderSize), CompressionMode.Decompress))
        using (var ms = new MemoryStream())
        {
            var buf = new byte[81920];
            int n;
            while ((n = z.Read(buf)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > MaxBody) throw new InvalidDataException("Ubisoft manifest is too large");
            }
            body = ms.ToArray();
        }
        return ParseBody(body);
    }

    /// <summary>The protobuf part (field numbers after UplayDB's download.proto).</summary>
    internal static UbisoftManifest ParseBody(byte[] body)
    {
        var m = new ProtoMessage(body);
        var chunks = new List<UbiChunk>();
        var languages = new List<string>();
        uint version = 0;
        string? gameVersion = null;
        foreach (var f in m.Fields())
        {
            switch (f.Number)
            {
                case 4 when f.Wire == 2:
                    chunks.Add(ReadChunk(f.Message));
                    break;
                case 20 when f.Wire == 2:
                    gameVersion = f.Text;
                    break;
                case 22 when f.Wire == 0:
                    version = (uint)f.Value;
                    break;
                case 23 when f.Wire == 2:
                    if (f.Message.String(1) is { Length: > 0 } code) languages.Add(code);
                    break;
            }
        }
        return new UbisoftManifest { Version = version, GameVersion = gameVersion, Languages = languages, Chunks = chunks };
    }

    private static UbiChunk ReadChunk(ProtoMessage c)
    {
        uint id = 0;
        var optional = false;
        var language = "";
        var files = new List<UbiFile>();
        var uplayIds = new List<uint>();
        foreach (var f in c.Fields())
        {
            switch (f.Number)
            {
                case 1 when f.Wire == 0: id = (uint)f.Value; break;
                case 2 when f.Wire == 0: optional = f.Value == 1; break;
                case 3 when f.Wire == 2: files.Add(ReadFile(f.Message)); break;
                case 4 or 8 when f.Wire == 0: if (f.Value != 0) uplayIds.Add((uint)f.Value); break;
                // a packed list of ids
                case 8 when f.Wire == 2: uplayIds.AddRange(Packed(f.Data)); break;
                case 5 when f.Wire == 2: language = f.Text; break;
            }
        }
        return new UbiChunk(id, optional, language, files, uplayIds.Distinct().ToList());
    }

    private static IEnumerable<uint> Packed(ReadOnlyMemory<byte> data)
    {
        var list = new List<uint>();
        var pos = 0;
        var span = data.Span;
        while (pos < span.Length)
        {
            ulong v = 0;
            for (var shift = 0; pos < span.Length; shift += 7)
            {
                if (shift >= 64) throw new InvalidDataException("Ubisoft manifest varint too long");
                var b = span[pos++];
                v |= (ulong)(b & 0x7f) << shift;
                if (b < 0x80) break;
            }
            if (v != 0) list.Add((uint)v);
        }
        return list;
    }

    private static UbiFile ReadFile(ProtoMessage file)
    {
        var name = "";
        ulong size = 0;
        var slices = new List<UbiSlice>();
        foreach (var f in file.Fields())
        {
            switch (f.Number)
            {
                case 1 when f.Wire == 2: name = f.Text; break;
                case 2 when f.Wire == 0: size = f.Value; break;
                // older manifests: only the slices' hashes
                case 4 when f.Wire == 2: slices.Add(new UbiSlice(f.Data.ToArray(), 0)); break;
                case 7 when f.Wire == 2:
                    var s = f.Message;
                    if (s.Field(3) is { Wire: 2 } sha) slices.Add(new UbiSlice(sha.Data.ToArray(), (uint)s.UInt(2)));
                    break;
            }
        }
        return new UbiFile(name, size, slices);
    }

    /// <summary>Where a slice lies below the game's download folder ("slices_v3/d/4D6E…").</summary>
    public string SlicePath(byte[] sha1)
    {
        if (sha1.Length == 0) throw new InvalidDataException("Ubisoft slice hash is empty");
        var hex = Convert.ToHexString(sha1);
        return Version switch
        {
            3 => $"slices_v3/{HashChar(hex)}/{hex}",
            2 => throw new InvalidDataException("Ubisoft manifests of version 2 aren't supported"),
            _ => $"slices/{hex}",
        };
    }

    /// <summary>The folder letter of a version-3 slice: its first two hex digits swapped, as a byte v → "0…v"[v/16 + (v odd ? 16 : 0)].</summary>
    internal static char HashChar(string hex)
    {
        if (hex.Length < 2) throw new InvalidDataException("Ubisoft slice hash is too short");
        var v = Convert.ToByte(new string([hex[1], hex[0]]), 16);
        return "0123456789abcdefghijklmnopqrstuv"[v / 16 + (v % 2 == 1 ? 16 : 0)];
    }
}
