using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Gamestash.Import;

namespace Gamestash.Tests.Import;

/// <summary>
/// Writes cache files the way LanCache's nginx does (ngx_http_file_cache_set_header, NGX_HTTP_CACHE_VERSION 5,
/// 64-bit layout), into the levels=2:2 folders named after the key's MD5.
/// </summary>
internal static class NginxFixture
{
    public const int Slice = 1 << 20;

    public sealed record Options
    {
        public int Status { get; init; } = 206;
        public ulong Version { get; init; } = 5;
        public string? Name { get; init; }
        public uint? Crc { get; init; }
        public int? BodyStartDelta { get; init; }
        public int CutBody { get; init; }
        public string ContentType { get; init; } = "application/x-steam-chunk";
        public bool ContentLength { get; init; } = true;
        public string? ContentRange { get; init; }
    }

    /// <summary>A slice as LanCache caches it: key = identity + path + "bytes=from-to" of the requested slice.</summary>
    public static string WriteSlice(string root, string ident, string uri, long total, long index, Func<long, long, byte[]> content, Options? o = null)
    {
        o ??= new Options();
        var from = index * Slice;
        var to = Math.Min(from + Slice, total) - 1;
        var key = $"{ident}{uri}bytes={from}-{from + Slice - 1}";
        var headers = new List<string>
        {
            "Server: nginx",
            "Date: Sun, 01 Nov 2026 10:00:00 GMT",
            $"Content-Type: {o.ContentType}",
        };
        if (o.ContentLength) headers.Add($"Content-Length: {to - from + 1}");
        if (o.Status == 206) headers.Add($"Content-Range: {o.ContentRange ?? $"bytes {from}-{to}/{total}"}");
        headers.Add("Last-Modified: Sat, 31 Oct 2026 09:00:00 GMT");
        return Write(root, key, o.Status, headers, content(from, to - from + 1), o);
    }

    public static string Write(string root, string key, int status, IEnumerable<string> headers, byte[] body, Options? o = null)
    {
        o ??= new Options();
        var keyBytes = Encoding.UTF8.GetBytes(key);
        var md5 = Convert.ToHexStringLower(MD5.HashData(keyBytes));
        var name = o.Name ?? md5;
        var dir = Path.Combine(root, md5[^2..], md5[^4..^2]);
        Directory.CreateDirectory(dir);

        var reason = status switch { 200 => "OK", 206 => "Partial Content", 302 => "Found", _ => "Whatever" };
        var stored = Encoding.Latin1.GetBytes($"HTTP/1.1 {status} {reason}\r\n{string.Join("", headers.Select(h => h + "\r\n"))}\r\n");
        var headerStart = NginxCacheFile.HeaderSize + 6 + keyBytes.Length + 1;
        var bodyStart = headerStart + stored.Length;

        var h = new byte[NginxCacheFile.HeaderSize];
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(0), o.Version);
        BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(8), 4_102_444_800); // valid_sec: far ahead, like CACHE_MAX_AGE 3650d
        BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(32), 1_793_437_200); // last_modified
        BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(40), 1_793_523_600); // date
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(48), o.Crc ?? NginxCacheFile.Crc32(keyBytes));
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(54), (ushort)headerStart);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(56), (ushort)(bodyStart + (o.BodyStartDelta ?? 0)));
        var etag = "\"abc123\""u8;
        h[58] = (byte)etag.Length;
        etag.CopyTo(h.AsSpan(59));

        var path = Path.Combine(dir, name);
        using var f = File.Create(path);
        f.Write(h);
        f.Write("\nKEY: "u8);
        f.Write(keyBytes);
        f.WriteByte((byte)'\n');
        f.Write(stored);
        f.Write(body.AsSpan(0, body.Length - o.CutBody));
        return path;
    }

    public static long BodyStart(string path)
    {
        var b = new byte[58];
        using var f = File.OpenRead(path);
        f.ReadExactly(b);
        return BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(56));
    }
}
