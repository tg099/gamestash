using System.Buffers.Binary;
using System.Collections.Concurrent;
using Dapper;
using Gamestash.Data;

namespace Gamestash.Steam;

/// <summary>
/// Depot manifests on disk, fetched once per manifest id (they never change): the line is slow and a big
/// game's manifest is several megabytes. Two files per manifest: a compact chunk list for the cache
/// comparisons, and SteamKit's full manifest (file names, chunk offsets) for later uses such as
/// importing a game folder or packing a game for a LAN party.
/// </summary>
public sealed class ManifestStore(GamestashConfig config, SteamStore store, ILogger<ManifestStore> log)
{
    private static ReadOnlySpan<byte> Magic => "GSMC1"u8;
    private readonly ConcurrentDictionary<(uint, ulong), Lazy<Task<ManifestChunks>>> _inflight = new();

    public string Dir => Path.Combine(config.DataDir, "steam", "manifests");
    private string ChunkFile(uint depot, ulong manifest) => Path.Combine(Dir, depot.ToString(), $"{manifest}.chunks");
    public string FullFile(uint depot, ulong manifest) => Path.Combine(Dir, depot.ToString(), $"{manifest}.manifest");

    public bool Has(uint depot, ulong manifest) => File.Exists(ChunkFile(depot, manifest));

    public ManifestChunks? Load(uint depot, ulong manifest)
    {
        var path = ChunkFile(depot, manifest);
        if (!File.Exists(path)) return null;
        try
        {
            return Read(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            log.LogWarning(e, "Manifest file {Path} unreadable, fetching it again", path);
            return null;
        }
    }

    /// <summary>The manifest from disk, else from Steam through <paramref name="fetch"/> (once, even if asked in parallel).</summary>
    public Task<ManifestChunks> GetAsync(uint depot, ulong manifest, Func<CancellationToken, Task<DownloadedManifest>> fetch, CancellationToken ct)
    {
        if (Load(depot, manifest) is { } m) return Task.FromResult(m);
        var key = (depot, manifest);
        var lazy = _inflight.GetOrAdd(key, _ => new Lazy<Task<ManifestChunks>>(async () =>
        {
            try
            {
                var d = await fetch(CancellationToken.None);
                Save(d);
                return d.Chunks;
            }
            finally
            {
                _inflight.TryRemove(key, out Lazy<Task<ManifestChunks>>? _);
            }
        }));
        return lazy.Value.WaitAsync(ct);
    }

    public void Save(DownloadedManifest d)
    {
        var m = d.Chunks;
        var path = ChunkFile(m.DepotId, m.ManifestId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tmp, Write(m));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            throw;
        }
        if (d.Full is not null)
        {
            // written next to it and swapped in: a crash halfway leaves no cut-off manifest that looks whole
            var full = FullFile(m.DepotId, m.ManifestId);
            var fullTmp = $"{full}.{Guid.NewGuid():N}.tmp";
            try
            {
                d.Full.SaveToFile(fullTmp);
                File.Move(fullTmp, full, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.LogWarning(e, "Could not keep the full manifest of depot {Depot}", m.DepotId);
                try { File.Delete(fullTmp); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            }
        }
        store.SaveManifest(m);
    }

    public static byte[] Write(ManifestChunks m)
    {
        var buf = new byte[Magic.Length + 4 + 8 + 4 + m.Chunks.Count * 28];
        var span = buf.AsSpan();
        Magic.CopyTo(span);
        var o = Magic.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(span[o..], m.DepotId); o += 4;
        BinaryPrimitives.WriteUInt64LittleEndian(span[o..], m.ManifestId); o += 8;
        BinaryPrimitives.WriteInt32LittleEndian(span[o..], m.Chunks.Count); o += 4;
        foreach (var c in m.Chunks)
        {
            if (c.Sha.Length != 40) throw new InvalidDataException($"chunk id {c.Sha}");
            Convert.FromHexString(c.Sha).CopyTo(span.Slice(o, 20));
            o += 20;
            BinaryPrimitives.WriteUInt32LittleEndian(span[o..], c.Compressed); o += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(span[o..], c.Uncompressed); o += 4;
        }
        return buf;
    }

    public static ManifestChunks Read(byte[] data)
    {
        var span = data.AsSpan();
        if (span.Length < Magic.Length + 16 || !span[..Magic.Length].SequenceEqual(Magic)) throw new InvalidDataException("not a chunk list");
        var o = Magic.Length;
        var depot = BinaryPrimitives.ReadUInt32LittleEndian(span[o..]); o += 4;
        var manifest = BinaryPrimitives.ReadUInt64LittleEndian(span[o..]); o += 8;
        var count = BinaryPrimitives.ReadInt32LittleEndian(span[o..]); o += 4;
        if (count < 0 || span.Length != o + (long)count * 28) throw new InvalidDataException("truncated chunk list");
        var chunks = new ChunkRef[count];
        for (var i = 0; i < count; i++)
        {
            var sha = Convert.ToHexStringLower(span.Slice(o, 20)); o += 20;
            var comp = BinaryPrimitives.ReadUInt32LittleEndian(span[o..]); o += 4;
            var unc = BinaryPrimitives.ReadUInt32LittleEndian(span[o..]); o += 4;
            chunks[i] = new ChunkRef(sha, comp, unc);
        }
        return new ManifestChunks(depot, manifest, chunks);
    }
}

/// <summary>How much of a game's current version is in the cache.</summary>
/// <param name="Version">the depot manifests the numbers are for (compared to spot a new version)</param>
/// <param name="Exact">from the manifests' chunk lists; otherwise estimated from the bytes per depot</param>
/// <param name="Stored">bytes the game's own depots held at the check (anything in them, old versions too)</param>
public sealed record CacheState(string Version, long Total, long Cached, int Chunks, int CachedChunks, bool Exact, long CheckedAt, long? Stored = null)
{
    public long Missing => Math.Max(0, Total - Cached);
    public bool Complete => Total > 0 && Cached >= Total;
}

/// <summary>A chunk that has to come from the internet.</summary>
public readonly record struct MissingChunk(uint DepotId, ChunkRef Chunk)
{
    public string Path => $"/depot/{DepotId}/chunk/{Chunk.Sha}";
}

/// <summary>Compares manifests with the cache index: which chunks a PC would get from the cache.</summary>
public sealed class CacheCheck(Db db, TimeProvider time)
{
    private (long At, Dictionary<uint, long> Bytes) _depotBytes = (0, []);
    private readonly Lock _gate = new();

    public static string VersionOf(IEnumerable<SelectedDepot> depots) =>
        string.Join(',', depots.OrderBy(d => d.DepotId).Select(d => $"{d.DepotId}:{d.Manifest.Gid}"));

    /// <summary>The chunks of a depot that are completely in the cache (as Steam would ask for them).</summary>
    public HashSet<string> CachedChunks(uint depot)
    {
        using var c = db.Open();
        var prefix = $"/depot/{depot}/chunk/";
        return c.Query<string>(
                "SELECT uri FROM cache_objects WHERE service = 'steam' AND grp = @grp AND ident = 'steam' AND total IS NOT NULL AND stored_bytes >= total",
                new { grp = depot.ToString() })
            .Where(u => u.StartsWith(prefix, StringComparison.Ordinal))
            .Select(u => u[prefix.Length..].ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Bytes stored for these depots right now.</summary>
    public long StoredBytes(IEnumerable<uint> depots)
    {
        var groups = depots.Select(d => d.ToString()).ToList();
        if (groups.Count == 0) return 0;
        using var c = db.Open();
        return c.ExecuteScalar<long>("SELECT COALESCE(SUM(stored_bytes), 0) FROM cache_objects WHERE service = 'steam' AND grp IN @groups", new { groups });
    }

    /// <summary>
    /// The exact comparison; returns the state and what is missing. Depots in <paramref name="shared"/> (the
    /// redistributables every game installs) count as cached only once something of the game itself is:
    /// one game's DirectX in the cache doesn't make every other game "1 %" there.
    /// </summary>
    public static (CacheState State, List<MissingChunk> Missing) Diff(string version, IEnumerable<ManifestChunks> manifests, Func<uint, IReadOnlySet<string>> cached, long now,
        IReadOnlySet<uint>? shared = null)
    {
        long total = 0, own = 0, common = 0;
        int chunks = 0, ownChunks = 0, commonChunks = 0;
        var missing = new List<MissingChunk>();
        foreach (var m in manifests)
        {
            var inCache = cached(m.DepotId);
            var isShared = shared?.Contains(m.DepotId) == true;
            foreach (var c in m.Chunks)
            {
                total += c.Compressed;
                chunks++;
                if (inCache.Contains(c.Sha))
                {
                    if (isShared)
                    {
                        common += c.Compressed;
                        commonChunks++;
                    }
                    else
                    {
                        own += c.Compressed;
                        ownChunks++;
                    }
                }
                else missing.Add(new MissingChunk(m.DepotId, c));
            }
        }
        var counts = own > 0 || shared is null;
        return (new CacheState(version, total, own + (counts ? common : 0), chunks, ownChunks + (counts ? commonChunks : 0), true, now), missing);
    }

    /// <summary>Without manifests: bytes stored per depot, capped at the manifest's download size. Shared depots as in <see cref="Diff"/>.</summary>
    public static CacheState Estimate(string version, IEnumerable<SelectedDepot> depots, IReadOnlyDictionary<uint, long> depotBytes, long now)
    {
        long total = 0, own = 0, common = 0;
        foreach (var d in depots)
        {
            total += d.Manifest.Download;
            var have = Math.Min(d.Manifest.Download, depotBytes.GetValueOrDefault(d.DepotId));
            if (d.Shared) common += have;
            else own += have;
        }
        return new CacheState(version, total, own > 0 ? own + common : 0, 0, 0, false, now);
    }

    /// <summary>
    /// Bytes in the cache per Steam depot; summing millions of rows takes a moment, so it is kept for a minute,
    /// unless something left the cache since (<paramref name="removedAt"/>, unix seconds).
    /// </summary>
    public IReadOnlyDictionary<uint, long> DepotBytes(bool fresh = false, long removedAt = 0)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        lock (_gate)
        {
            if (!fresh && now - _depotBytes.At < 60 && removedAt < _depotBytes.At) return _depotBytes.Bytes;
            using var c = db.Open();
            var map = new Dictionary<uint, long>();
            foreach (var (grp, bytes) in c.Query<(string, long)>("SELECT grp, SUM(stored_bytes) FROM cache_objects WHERE service = 'steam' GROUP BY grp"))
                if (uint.TryParse(grp, out var d)) map[d] = bytes;
            _depotBytes = (now, map);
            return map;
        }
    }
}
