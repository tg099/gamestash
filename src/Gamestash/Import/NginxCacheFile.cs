using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Gamestash.Proxy;
using Microsoft.Win32.SafeHandles;

namespace Gamestash.Import;

/// <summary>Why a file in the LanCache folder is not taken over. The names are the API's and the UI's keys.</summary>
public enum SkipReason
{
    /// <summary>nginx's temporary file of a download that never finished ("{md5}.0000000042")</summary>
    Temp,
    /// <summary>anything that isn't a cache file at all (logs, notes, other folders' content)</summary>
    Foreign,
    /// <summary>a cache file of another nginx version, or with a damaged header</summary>
    Header,
    /// <summary>the key line doesn't match the header (checksum, file name, length)</summary>
    Key,
    /// <summary>not an answer that can be served: a redirect, an error, a 200 for a part of a file</summary>
    Status,
    /// <summary>the stored body is shorter or longer than the stored headers say: the file is cut off or damaged</summary>
    Length,
    /// <summary>LanCache ran with a slice size other than 1 MiB, or the file holds more than one slice</summary>
    Slice,
    /// <summary>no permission to read the file or the folder</summary>
    Permission,
    /// <summary>could not be read for another reason</summary>
    Unreadable,
    /// <summary>the same piece is already in the cache, from Gamestash itself or an earlier import</summary>
    Known,
    /// <summary>the cache already holds a different version of that file (another total size)</summary>
    Changed,
}

/// <summary>One slice of a cached URL as LanCache stored it.</summary>
/// <param name="Ident">first part of the cache key: "steam", a platform name or a host</param>
/// <param name="Uri">the path as nginx's $uri saw it</param>
/// <param name="Index">which 1 MiB slice of the URL this is</param>
/// <param name="DataOffset">where the body starts in the file</param>
/// <param name="Size">body length</param>
/// <param name="Total">size of the whole URL</param>
public sealed record NginxCacheEntry(
    string Ident,
    string Uri,
    long Index,
    long DataOffset,
    int Size,
    long Total,
    string? ContentType,
    string? ContentEncoding,
    string? LastModified);

/// <summary>Either the entry or why the file was skipped.</summary>
public readonly record struct NginxParse(NginxCacheEntry? Entry, SkipReason Reason);

/// <summary>
/// Reads one file of an nginx proxy cache (LanCache: <c>proxy_cache_path … levels=2:2</c>, <c>slice 1m</c>,
/// <c>proxy_cache_key $cacheidentifier$uri$slice_range</c>). Layout of such a file, as written by
/// ngx_http_file_cache_set_header (nginx src/http/ngx_http_cache.h, NGX_HTTP_CACHE_VERSION 5, 64-bit):
/// <code>
///   0  ngx_uint_t version        8 bytes, = 5
///   8  time_t valid_sec, updating_sec, error_sec, last_modified, date   5 × 8 bytes
///  48  uint32_t crc32            CRC-32 of the key
///  52  u_short valid_msec
///  54  u_short header_start      = 336 + 6 + key length + 1: where the stored response starts
///  56  u_short body_start        where the body starts
///  58  u_char etag_len, etag[128], vary_len, vary[128], variant[16]
/// 336  "\nKEY: " key "\n"
///      "HTTP/1.1 206 Partial Content\r\n" headers "\r\n\r\n"   (the upstream response as received)
///      body
/// </code>
/// The file is named after the MD5 of the key. Everything is cross-checked; a file that doesn't add up
/// is skipped, never guessed at, because serving wrong bytes to a game installer is worse than a miss.
/// </summary>
public static partial class NginxCacheFile
{
    public const int Version = 5;
    public const int HeaderSize = 336;
    private const int OffCrc = 48, OffHeaderStart = 54, OffBodyStart = 56, OffVaryLen = 187, OffVariant = 316;
    private static ReadOnlySpan<byte> KeyPrefix => "\nKEY: "u8;
    private const int FirstRead = 4096;

    [GeneratedRegex(@"^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex CacheName();

    [GeneratedRegex(@"^[0-9a-f]{32}\.\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex TempName();

    // $slice_range as the slice module sets it: "bytes=0-1048575"
    [GeneratedRegex(@"bytes=(\d+)-(\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex SliceRange();

    [GeneratedRegex(@"^bytes (\d+)-(\d+)/(\d+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ContentRange();

    /// <summary>Cheap check on the name alone, before the file is opened.</summary>
    public static SkipReason? ByName(string fileName)
    {
        if (CacheName().IsMatch(fileName)) return null;
        return TempName().IsMatch(fileName) ? SkipReason.Temp : SkipReason.Foreign;
    }

    public static NginxParse Parse(string path) => Parse(path, -1);

    /// <param name="length">the file's size if already known from the directory listing, else -1</param>
    public static NginxParse Parse(string path, long length)
    {
        var name = Path.GetFileName(path);
        if (ByName(name) is { } byName) return Skip(byName);
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (length < 0) length = RandomAccess.GetLength(handle);
            if (length < HeaderSize + KeyPrefix.Length + 2) return Skip(SkipReason.Header);
            var buf = new byte[(int)Math.Min(length, FirstRead)];
            var read = ReadAll(handle, buf, 0);
            if (read < HeaderSize) return Skip(SkipReason.Header);
            var bodyStart = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(OffBodyStart));
            if (bodyStart > read && bodyStart <= length)
            {
                // unusually long stored headers: read up to the body
                var more = new byte[bodyStart];
                buf.AsSpan(0, read).CopyTo(more);
                read += ReadAll(handle, more, read);
                buf = more;
            }
            return Parse(buf.AsSpan(0, read), name, length);
        }
        catch (UnauthorizedAccessException)
        {
            return Skip(SkipReason.Permission);
        }
        catch (IOException)
        {
            return Skip(SkipReason.Unreadable);
        }
    }

    private static int ReadAll(SafeFileHandle handle, byte[] buf, int from)
    {
        var n = from;
        while (n < buf.Length)
        {
            var r = RandomAccess.Read(handle, buf.AsSpan(n), n);
            if (r <= 0) break;
            n += r;
        }
        return n - from;
    }

    /// <summary>Parses the start of a cache file (at least up to its body).</summary>
    /// <param name="head">the first bytes of the file</param>
    /// <param name="fileName">its name: the MD5 of the key</param>
    /// <param name="length">the size of the whole file</param>
    public static NginxParse Parse(ReadOnlySpan<byte> head, string fileName, long length)
    {
        if (head.Length < HeaderSize) return Skip(SkipReason.Header);
        // a 64-bit ngx_uint_t: the upper half must be 0, else it's another layout or garbage
        if (BinaryPrimitives.ReadUInt64LittleEndian(head) != Version) return Skip(SkipReason.Header);
        var headerStart = BinaryPrimitives.ReadUInt16LittleEndian(head[OffHeaderStart..]);
        var bodyStart = BinaryPrimitives.ReadUInt16LittleEndian(head[OffBodyStart..]);
        if (headerStart <= HeaderSize + KeyPrefix.Length + 1 || bodyStart < headerStart || bodyStart > length || bodyStart > head.Length)
            return Skip(SkipReason.Header);

        // the key line
        if (!head[HeaderSize..].StartsWith(KeyPrefix) || head[headerStart - 1] != (byte)'\n') return Skip(SkipReason.Key);
        var keyBytes = head[(HeaderSize + KeyPrefix.Length)..(headerStart - 1)];
        if (keyBytes.IndexOfAny((byte)'\n', (byte)'\r', (byte)0) >= 0) return Skip(SkipReason.Key);
        if (Crc32(keyBytes) != BinaryPrimitives.ReadUInt32LittleEndian(head[OffCrc..])) return Skip(SkipReason.Key);
        // the name is the MD5 of the key; with Vary it's the MD5 of key + variant, stored in the header
        var md5 = Convert.ToHexStringLower(MD5.HashData(keyBytes));
        var named = md5 == fileName || (head[OffVaryLen] > 0 && Convert.ToHexStringLower(head.Slice(OffVariant, 16)) == fileName);
        if (!named) return Skip(SkipReason.Key);
        string key;
        try
        {
            key = new UTF8Encoding(false, true).GetString(keyBytes);
        }
        catch (DecoderFallbackException)
        {
            return Skip(SkipReason.Key);
        }

        // "steam/depot/1/chunk/abcbytes=0-1048575": identity up to the first "/", then $uri, then $slice_range
        var slash = key.IndexOf('/');
        if (slash <= 0) return Skip(SkipReason.Key);
        var ident = key[..slash];
        var rest = key[slash..];
        long? keyFrom = null;
        if (SliceRange().Match(rest) is { Success: true } kr)
        {
            if (!long.TryParse(kr.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var kf)
                || !long.TryParse(kr.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var kt))
                return Skip(SkipReason.Key);
            // the slice module asks for exactly one slice: anything else means another slice size
            if (kf % CacheStore.SliceSize != 0 || kt - kf + 1 != CacheStore.SliceSize) return Skip(SkipReason.Slice);
            keyFrom = kf;
            rest = rest[..kr.Index];
        }
        var rawUri = rest;
        if (rawUri.Length == 0 || rawUri[0] != '/') return Skip(SkipReason.Key);
        // nginx stores $uri URL-decoded, whereas CacheProxy keys by RawTarget (percent-encoded path)
        var uri = new Microsoft.AspNetCore.Http.PathString(rawUri).ToUriComponent();

        // the stored response: status line and headers, ending exactly where the body starts
        var stored = head[headerStart..bodyStart];
        if (stored.Length < 16 || !stored.EndsWith("\r\n\r\n"u8)) return Skip(SkipReason.Header);
        var text = Encoding.Latin1.GetString(stored[..^4]);
        var lines = text.Split("\r\n");
        var status = StatusOf(lines[0]);
        if (status is null) return Skip(SkipReason.Header);

        string? contentRange = null, contentLength = null, contentType = null, contentEncoding = null, lastModified = null;
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) return Skip(SkipReason.Header);
            var hn = lines[i].AsSpan(0, colon).Trim();
            var hv = lines[i][(colon + 1)..].Trim();
            if (hn.Equals("Content-Range", StringComparison.OrdinalIgnoreCase)) contentRange = hv;
            else if (hn.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) contentLength = hv;
            else if (hn.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) contentType = hv;
            else if (hn.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)) contentEncoding = hv;
            else if (hn.Equals("Last-Modified", StringComparison.OrdinalIgnoreCase)) lastModified = hv;
        }

        var body = length - bodyStart;
        if (contentLength is not null && (!long.TryParse(contentLength, NumberStyles.None, CultureInfo.InvariantCulture, out var cl) || cl != body))
            return Skip(SkipReason.Length);
        long from, total;
        if (status == 206)
        {
            if (contentRange is null || ContentRange().Match(contentRange) is not { Success: true } cr) return Skip(SkipReason.Header);
            // numbers too long for a long are damage, not a reason to stop the whole import
            if (!long.TryParse(cr.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out from)
                || !long.TryParse(cr.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var to)
                || !long.TryParse(cr.Groups[3].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out total))
                return Skip(SkipReason.Header);
            if (to < from || to >= total) return Skip(SkipReason.Header);
            if (to - from + 1 != body) return Skip(SkipReason.Length);
            if (keyFrom is null || keyFrom != from) return Skip(SkipReason.Slice);
            // a whole slice, or the last one of the file: never more than one slice, the proxy serves it as one
            if (body > CacheStore.SliceSize || (body != CacheStore.SliceSize && to != total - 1)) return Skip(SkipReason.Slice);
        }
        else if (status == 200)
        {
            // the whole file in one answer: only usable as slice 0 of a file no larger than a slice
            if (keyFrom is not null and not 0) return Skip(SkipReason.Status);
            if (body > CacheStore.SliceSize) return Skip(SkipReason.Slice);
            from = 0;
            total = body;
        }
        else return Skip(SkipReason.Status);
        if (body <= 0) return Skip(SkipReason.Length);

        return new NginxParse(new NginxCacheEntry(ident, uri, from / CacheStore.SliceSize, bodyStart, (int)body, total,
            contentType, contentEncoding is { Length: > 0 } ce && !ce.Equals("identity", StringComparison.OrdinalIgnoreCase) ? ce : null,
            lastModified), default);
    }

    private static int? StatusOf(string line)
    {
        // "HTTP/1.1 206 Partial Content"
        if (!line.StartsWith("HTTP/", StringComparison.Ordinal)) return null;
        var parts = line.Split(' ', 3);
        return parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : null;
    }

    private static NginxParse Skip(SkipReason r) => new(null, r);

    // ------------------------------------------------------------------ CRC-32 (IEEE, as ngx_crc32)
    private static readonly uint[] Table = MakeTable();

    private static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data) c = Table[(c ^ b) & 0xff] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
