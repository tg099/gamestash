using System.Collections.Concurrent;
using Dapper;
using Gamestash.Data;
using Gamestash.Notify;
using Microsoft.Data.Sqlite;

namespace Gamestash.Proxy;

/// <summary>Identity of a cached URL: the cache key parts plus where it came from.</summary>
public sealed record ObjectKey(string Ident, string Uri, string Service, string Host)
{
    /// <summary>What the object belongs to: the depot for Steam, else the host (see <see cref="CacheGroups"/>).</summary>
    public string Group => CacheGroups.Of(Service, Host, Uri);
}

/// <summary>Groups cached objects into what games are made of.</summary>
public static partial class CacheGroups
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^/depot/(\d+)/", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex SteamDepot();

    /// <summary>
    /// Steam: the depot. Epic: the build's folder on the CDN, which holds its manifests and chunks and stays
    /// the same across versions ("/Builds/Org/o-…/…/default"). Battle.net: the product's CDN folder
    /// ("/tpr/wow"). Ubisoft: the game's download folder ("/uplaypc/downloads/635"). Everything else: the
    /// host. Mirrored in the core-004 and ubisoft-001 migrations.
    /// </summary>
    private const string UplayDownloads = "/uplaypc/downloads/";

    public static string Of(string service, string host, string uri)
    {
        switch (service)
        {
            case "steam" when SteamDepot().Match(uri) is { Success: true } m:
                return m.Groups[1].Value;
            case "epicgames":
                var chunks = uri.IndexOf("/Chunks", StringComparison.Ordinal);
                if (chunks > 0) return uri[..chunks];
                if (uri.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase) && uri.LastIndexOf('/') is > 0 and var slash) return uri[..slash];
                return host;
            case "blizzard" when uri.StartsWith("/tpr/", StringComparison.Ordinal) && uri.IndexOf('/', 5) is > 5 and var end:
                return uri[..end];
            case "uplay" when uri.StartsWith(UplayDownloads, StringComparison.Ordinal) && uri.IndexOf('/', UplayDownloads.Length) is var folderEnd && folderEnd > UplayDownloads.Length:
                return uri[..folderEnd];
            default:
                return host;
        }
    }
}

/// <summary>What is known about a cached URL as a whole.</summary>
public sealed record ObjectMeta(long Id, long? Total, string? ContentType, string? ContentEncoding, string? LastModified, string? ETag = null);

/// <summary>Objects removed because the cache was full, summed per platform and group.</summary>
public sealed record Evicted(string Service, string Group, long Bytes, long Objects);

/// <summary>Where the bytes of one slice are: a file and the position of the data inside it.</summary>
public sealed record SliceLocation(string Path, long Offset, int Size);

/// <summary>Response details stored with every slice so a hit can answer like the original server.</summary>
public sealed record SliceMeta(long? Total, string? ContentType, string? ContentEncoding, string? LastModified, string? ETag = null);

/// <summary>
/// The cache on disk. Every slice is one file named after its object and index; SQLite keeps the index.
/// Files are written to a temp folder first and moved into place when complete, so a crash never leaves
/// a half-written slice behind that looks valid.
/// </summary>
public sealed class CacheStore : BackgroundService
{
    public const int SliceSize = 1 << 20;

    /// <summary>Settings key of the size limit an admin set in the UI (bytes, 0 = not set).</summary>
    public const string LimitKey = "cache.max_bytes";

    private const int EvictBatchSlices = 512;
    private const long MaxHeadroomBytes = 50L << 30;
    private static readonly TimeSpan RecentGrace = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StaleTempAge = TimeSpan.FromHours(1);

    private readonly GamestashConfig _config;
    private readonly Db _db;
    private readonly TimeProvider _time;
    private readonly ILogger<CacheStore> _log;
    private readonly INotifier _notifier;
    private readonly ConcurrentDictionary<long, long> _touched = new();
    private readonly ConcurrentDictionary<string, byte> _activeTemps = new(StringComparer.Ordinal);
    private readonly Lock _commit = new();
    private readonly Settings _settings;
    private readonly Web.Changes _changes;
    private long _used;
    private long _ownUsed;
    private long _limitOverride;
    private long _fullNoticeAt;
    private long _removedAt;
    private volatile string? _writeProblem;
    private long _writeWarnedAt;
    private long _writeNoticeAt;

    /// <summary>Settings key: when something last left the cache (unix seconds), see <see cref="RemovedAt"/>.</summary>
    public const string RemovedKey = "cache.removed_at";

    public CacheStore(GamestashConfig config, Db db, Settings settings, TimeProvider time, INotifier notifier, Web.Changes changes, ILogger<CacheStore> log)
    {
        _config = config;
        _changes = changes;
        _db = db;
        _settings = settings;
        _time = time;
        _log = log;
        _limitOverride = settings.Get<long>(LimitKey);
        _removedAt = settings.Get<long>(RemovedKey);
        _notifier = notifier;
        DiskInfo = ReadDisk;
        Directory.CreateDirectory(TempDir);
        foreach (var stale in Directory.EnumerateFiles(TempDir)) TryDelete(stale);
        using var c = db.Open();
        _used = c.ExecuteScalar<long>("SELECT COALESCE(SUM(stored_bytes), 0) FROM cache_objects");
        _ownUsed = c.ExecuteScalar<long>("SELECT COALESCE(SUM(size), 0) FROM cache_slices WHERE file IS NULL");
    }

    public string Root => _config.CacheDir;
    public string TempDir => Path.Combine(_config.CacheDir, ".tmp");
    private long Now => _time.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>Bytes currently stored (own slices plus imported LanCache files).</summary>
    public long UsedBytes => Interlocked.Read(ref _used);

    /// <summary>Bytes stored in Gamestash's own cache folder (<c>cache_slices.file IS NULL</c>).</summary>
    public long OwnUsedBytes => Interlocked.Read(ref _ownUsed);

    public void RegisterTemp(string path) => _activeTemps[Path.GetFullPath(path)] = 0;

    public void UnregisterTemp(string path) => _activeTemps.TryRemove(Path.GetFullPath(path), out _);

    public bool IsTempActive(string fullPath) => _activeTemps.ContainsKey(Path.GetFullPath(fullPath));

    /// <summary>
    /// When data last left the cache (deleted, evicted, found missing), in unix seconds. A count of what is
    /// cached that was made before then (an exact check of a game) no longer holds.
    /// </summary>
    public long RemovedAt => Interlocked.Read(ref _removedAt);

    private void Removed()
    {
        // pages showing what is stored, or how much of a game is there, reload
        _changes.Storage();
        _changes.Games();
        var now = Now;
        if (Interlocked.Exchange(ref _removedAt, now) == now) return;
        try
        {
            _settings.Set(RemovedKey, now);
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            _log.LogWarning(e, "Could not note the time of a removal");
        }
    }

    /// <summary>
    /// How much the cache may hold: the size set in the UI, else the one from the environment, else the disk
    /// minus headroom (5 % capped at 50 GiB); never more than the cache disk allows for Gamestash's own files.
    /// </summary>
    public long LimitBytes
    {
        get
        {
            var (total, free) = Disk();
            var ownLimit = DiskOwnLimitOf(total, free);
            var imported = Math.Max(0, UsedBytes - OwnUsedBytes);
            var byDisk = ownLimit + imported;
            var max = MaxBytes;
            return max > 0 ? Math.Min(max, byDisk) : byDisk;
        }
    }

    private static long Headroom(long diskTotal) => Math.Min(diskTotal / 20, MaxHeadroomBytes);

    private long DiskOwnLimitOf(long diskTotal, long diskFree) =>
        Math.Max(OwnUsedBytes + diskFree - Headroom(diskTotal), 0);

    /// <summary>The size limit in effect before the disk is considered (0 = only the disk counts).</summary>
    public long MaxBytes => Interlocked.Read(ref _limitOverride) is > 0 and var o ? o : _config.CacheMaxBytes;

    /// <summary>The limit an admin set in the UI (0 = none, the environment's or the disk's applies).</summary>
    public long LimitOverride
    {
        get => Interlocked.Read(ref _limitOverride);
        set
        {
            var v = Math.Max(0, value);
            _settings.Set(LimitKey, v);
            Interlocked.Exchange(ref _limitOverride, v);
        }
    }

    /// <summary>
    /// Why the last attempt to store a download failed (disk full or read-only, folder gone, index not
    /// writable), as long as nothing was stored since; null while storing works. Meanwhile PCs download
    /// past the cache (see <see cref="SliceFetcher"/>).
    /// </summary>
    public string? WriteProblem => DatabaseCorrupt ? "SQLite database corruption detected" : _writeProblem;

    internal bool DatabaseCorrupt => _db.Corrupt;

    internal void CheckForCorruption(Exception error)
    {
        if (error is SqliteException e && Db.IsCorruption(e)) _db.ReportCorruption(e, _log);
    }

    /// <summary>A download could not be stored.</summary>
    public void WriteFailed(Exception e)
    {
        CheckForCorruption(e);
        _writeProblem = e.Message;
        var now = Now;
        // said once in a while, not for every slice; of several downloads failing at the same moment, one says it
        if (Due(ref _writeWarnedAt, now, 600))
            _log.LogWarning("The cache can't store downloads ({Message}): PCs download past the cache until it can again", e.Message);
        if (Due(ref _writeNoticeAt, now, 86400))
        {
            var detail = e.Message;
            _notifier.Notify(NoticeKind.Problem, t => t.CacheNotWritable(detail));
        }
    }

    /// <summary>True for exactly one caller once <paramref name="every"/> seconds have passed since <paramref name="last"/>, which it moves on.</summary>
    private static bool Due(ref long last, long now, long every)
    {
        var seen = Interlocked.Read(ref last);
        return now - seen >= every && Interlocked.CompareExchange(ref last, now, seen) == seen;
    }

    /// <summary>A download was stored: storing works (again).</summary>
    public void WriteWorked()
    {
        if (_writeProblem is null || DatabaseCorrupt) return;
        _writeProblem = null;
        _log.LogInformation("The cache stores downloads again");
    }

    /// <summary>Raised after the cache made room by removing what was unused longest.</summary>
    public event Action<IReadOnlyList<Evicted>>? MadeRoom;

    /// <summary>Size and free space of the disk the cache is on.</summary>
    public (long Total, long Free) Disk() => DiskInfo();

    /// <summary>Reads <see cref="Disk"/>; tests replace it, so they don't depend on how full the machine's disk is.</summary>
    internal Func<(long Total, long Free)> DiskInfo { get; set; }

    private (long Total, long Free) ReadDisk()
    {
        try
        {
            var drive = new DriveInfo(Root);
            return (drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
    }

    public ObjectMeta? Find(string ident, string uri)
    {
        using var c = _db.Open();
        return c.QuerySingleOrDefault<ObjectMeta>(
            "SELECT id AS Id, total AS Total, content_type AS ContentType, content_encoding AS ContentEncoding, last_modified AS LastModified, etag AS ETag FROM cache_objects WHERE ident = @ident AND uri = @uri",
            new { ident, uri });
    }

    /// <param name="touch">counts as a use (for "least recently used"); Gamestash's own reads don't</param>
    public SliceLocation? FindSlice(long objectId, long idx, bool touch = true, string? ident = null, string? uri = null)
    {
        using var c = _db.Open();
        var row = ident is not null && uri is not null
            ? c.QuerySingleOrDefault<(string? File, long Offset, long Size, string Service)>(
                """
                SELECT s.file, s.data_offset, s.size, o.service FROM cache_slices s JOIN cache_objects o ON o.id = s.object_id
                WHERE s.object_id = @objectId AND s.idx = @idx AND o.ident = @ident AND o.uri = @uri
                """,
                new { objectId, idx, ident, uri })
            : c.QuerySingleOrDefault<(string? File, long Offset, long Size, string Service)>(
                """
                SELECT s.file, s.data_offset, s.size, o.service FROM cache_slices s JOIN cache_objects o ON o.id = s.object_id
                WHERE s.object_id = @objectId AND s.idx = @idx
                """,
                new { objectId, idx });
        if (row == default) return null;
        if (touch) _touched[objectId] = Now;
        return new SliceLocation(row.File ?? PathOf(row.Service, objectId, idx), row.Offset, (int)row.Size);
    }

    public string NewTempFile() => Path.Combine(TempDir, Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Moves a finished slice into the cache. If the server now reports a different total size, ETag or
    /// Last-Modified, the URL's content changed: a new object id is created and old slices are deleted after commit.
    /// </summary>
    public (long ObjectId, SliceLocation Location) Commit(ObjectKey key, SliceMeta meta, long idx, string tempFile, int size)
    {
        var (id, locations, _) = CommitMany(key, meta, [(idx, tempFile, size)]);
        return (id, locations[0]);
    }

    /// <summary>
    /// Moves one or more finished slices of the same URL into the cache in one transaction, so readers never
    /// observe a partially committed multi-slice object or an overwritten live file on rollback.
    /// When <paramref name="onlyIfAbsent"/> is true and an entry for <paramref name="key"/> already exists,
    /// aborts without modifying the cache and returns <c>Committed = false</c>.
    /// </summary>
    public (long ObjectId, IReadOnlyList<SliceLocation> Locations, bool Committed) CommitMany(
        ObjectKey key, SliceMeta meta, IReadOnlyList<(long Idx, string TempFile, int Size)> slices, bool onlyIfAbsent = false)
    {
        if (slices.Count == 0) throw new ArgumentException("At least one slice is required.", nameof(slices));
        var now = Now;
        var toDeleteAfter = new List<string>();
        long id;
        List<SliceLocation> locations;

        lock (_commit)
        {
            var movedNew = new List<(string TempFile, string TargetPath)>();
            var backups = new List<(string BackupPath, string TargetPath)>();
            long dropped = 0;
            long droppedOwn = 0;

            try
            {
                using var c = _db.Open();
                using var tx = c.BeginTransaction();
                var existing = c.QuerySingleOrDefault<(long Id, long? Total, string? ETag, string? LastModified)>(
                    "SELECT id, total, etag, last_modified FROM cache_objects WHERE ident = @Ident AND uri = @Uri", key, tx);

                if (onlyIfAbsent && existing != default)
                    return (existing.Id, [], false);

                var changed = existing != default && ContentChanged(existing, meta);
                if (existing == default || changed)
                {
                    if (changed)
                    {
                        _log.LogInformation("Content changed upstream, replacing old slices of {Host}{Uri}", key.Host, key.Uri);
                        var (d, dOwn) = DeleteSlices(c, tx, existing.Id, key.Service, toDeleteAfter);
                        dropped += d;
                        droppedOwn += dOwn;
                        c.Execute("DELETE FROM cache_objects WHERE id = @id", new { id = existing.Id }, tx);
                    }
                    // AUTOINCREMENT guarantees a fresh id so new files never overwrite the previous object's live files
                    id = c.ExecuteScalar<long>(
                        """
                        INSERT INTO cache_objects (ident, uri, service, host, grp, total, content_type, content_encoding, last_modified, etag, created_at, last_access)
                        VALUES (@Ident, @Uri, @Service, @Host, @Group, @total, @ct, @ce, @lm, @etag, @now, @now) RETURNING id
                        """,
                        new { key.Ident, key.Uri, key.Service, key.Host, key.Group, total = meta.Total, ct = meta.ContentType, ce = meta.ContentEncoding, lm = meta.LastModified, etag = meta.ETag, now }, tx);
                }
                else
                {
                    id = existing.Id;
                    c.Execute(
                        """
                        UPDATE cache_objects SET total = COALESCE(@total, total), content_type = COALESCE(@ct, content_type),
                            content_encoding = COALESCE(@ce, content_encoding), last_modified = COALESCE(@lm, last_modified),
                            etag = COALESCE(@etag, etag), last_access = @now
                        WHERE id = @id
                        """,
                        new { id, total = meta.Total, ct = meta.ContentType, ce = meta.ContentEncoding, lm = meta.LastModified, etag = meta.ETag, now }, tx);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(PathOf(key.Service, id, slices[0].Idx))!);
                locations = new List<SliceLocation>(slices.Count);
                long addedTotal = 0;
                long replacedTotal = 0;
                long replacedOwnTotal = 0;

                foreach (var (idx, tempFile, size) in slices)
                {
                    var path = PathOf(key.Service, id, idx);
                    var old = c.QuerySingleOrDefault<(long Size, string? File)>(
                        "SELECT size, file FROM cache_slices WHERE object_id = @id AND idx = @idx", new { id, idx }, tx);
                    var hasOld = old != default;
                    if (hasOld)
                    {
                        replacedTotal += old.Size;
                        if (old.File is null) replacedOwnTotal += old.Size;
                        else if (OwnsForeignFile(old.File)) toDeleteAfter.Add(old.File);
                    }
                    addedTotal += size;

                    if (hasOld && old.File is null && old.Size == size && TryFileLength(path) == size)
                    {
                        // identical committed own slice is already intact on disk: keep it untouched to avoid disturbing readers
                        toDeleteAfter.Add(tempFile);
                    }
                    else
                    {
                        if (hasOld && old.File is null && File.Exists(path))
                        {
                            var backup = NewTempFile();
                            File.Move(path, backup, overwrite: true);
                            backups.Add((backup, path));
                            toDeleteAfter.Add(backup);
                        }
                        File.Move(tempFile, path, overwrite: true);
                        movedNew.Add((tempFile, path));
                    }

                    c.Execute(
                        "INSERT OR REPLACE INTO cache_slices (object_id, idx, size) VALUES (@id, @idx, @size)",
                        new { id, idx, size }, tx);
                    locations.Add(new SliceLocation(path, 0, size));
                }

                c.Execute(
                    """
                    UPDATE cache_objects SET stored_bytes = stored_bytes + @delta,
                        slice_count = (SELECT COUNT(*) FROM cache_slices WHERE object_id = @id) WHERE id = @id
                    """,
                    new { id, delta = addedTotal - replacedTotal }, tx);
                tx.Commit();
                Interlocked.Add(ref _used, addedTotal - replacedTotal - dropped);
                Interlocked.Add(ref _ownUsed, addedTotal - replacedOwnTotal - droppedOwn);
            }
            catch
            {
                // restore disk state before rethrowing so SQLite rollback never leaves live files overwritten or orphaned,
                // and temp files remain available for transient SQLITE_BUSY retries
                for (var i = movedNew.Count - 1; i >= 0; i--)
                {
                    var (tempFile, targetPath) = movedNew[i];
                    try { if (File.Exists(targetPath)) File.Move(targetPath, tempFile, overwrite: true); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { TryDelete(targetPath); }
                }
                for (var i = backups.Count - 1; i >= 0; i--)
                {
                    var (backupPath, targetPath) = backups[i];
                    try { if (File.Exists(backupPath)) File.Move(backupPath, targetPath, overwrite: true); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                throw;
            }
        }

        // old files are deleted outside the commit lock (safe because AUTOINCREMENT never reuses object ids)
        foreach (var f in toDeleteAfter) TryDelete(f);
        return (id, locations, true);
    }

    private static bool ContentChanged((long Id, long? Total, string? ETag, string? LastModified) existing, SliceMeta meta) =>
        (existing.Total is { } t && meta.Total is { } n && t != n)
        || (existing.ETag is { } et && meta.ETag is { } ne && !string.Equals(et, ne, StringComparison.Ordinal))
        || (existing.LastModified is { } lm && meta.LastModified is { } nlm && !string.Equals(lm, nlm, StringComparison.Ordinal));

    private static long TryFileLength(string path)
    {
        try { var fi = new FileInfo(path); return fi.Exists ? fi.Length : -1; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return -1; }
    }

    /// <summary>A slice whose file is gone or unreadable: forget it, so the next request downloads it again.</summary>
    public void Forget(long objectId, long idx)
    {
        var removed = false;
        lock (_commit)
        {
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            var row = c.QuerySingleOrDefault<(long Size, string? File)>(
                "SELECT size, file FROM cache_slices WHERE object_id = @objectId AND idx = @idx", new { objectId, idx }, tx);
            if (row == default) return;
            c.Execute("DELETE FROM cache_slices WHERE object_id = @objectId AND idx = @idx", new { objectId, idx }, tx);
            c.Execute("UPDATE cache_objects SET stored_bytes = MAX(0, stored_bytes - @size), slice_count = MAX(0, slice_count - 1) WHERE id = @objectId",
                new { objectId, size = row.Size }, tx);
            tx.Commit();
            Interlocked.Add(ref _used, -row.Size);
            if (row.File is null) Interlocked.Add(ref _ownUsed, -row.Size);
            removed = true;
        }
        if (removed) Removed();
    }

    /// <summary>
    /// Atomically re-checks a slice's DB metadata and disk file under the commit lock; forgets the slice
    /// (and optionally deletes the corrupt file) only if it still matches <paramref name="expectedSize"/> and
    /// is still missing or shorter than required on disk. Prevents racing with concurrent downloads.
    /// </summary>
    public bool CheckAndForgetSlice(long objectId, long idx, long expectedSize, bool deleteFile)
    {
        var removed = false;
        lock (_commit)
        {
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            var row = c.QuerySingleOrDefault<(long Size, string? File, long Offset, string Service)>(
                """
                SELECT s.size, s.file, s.data_offset, o.service FROM cache_slices s JOIN cache_objects o ON o.id = s.object_id
                WHERE s.object_id = @objectId AND s.idx = @idx
                """,
                new { objectId, idx }, tx);
            if (row == default || row.Size != expectedSize) return false;

            var path = row.File ?? PathOf(row.Service, objectId, idx);
            var len = TryFileLength(path);
            var ok = row.File is null ? len == row.Size : len >= row.Offset + row.Size;
            if (ok) return false;

            c.Execute("DELETE FROM cache_slices WHERE object_id = @objectId AND idx = @idx", new { objectId, idx }, tx);
            c.Execute("UPDATE cache_objects SET stored_bytes = MAX(0, stored_bytes - @size), slice_count = MAX(0, slice_count - 1) WHERE id = @objectId",
                new { objectId, size = row.Size }, tx);
            tx.Commit();
            Interlocked.Add(ref _used, -row.Size);
            if (row.File is null) Interlocked.Add(ref _ownUsed, -row.Size);
            if (deleteFile && (row.File is null || OwnsForeignFile(row.File))) TryDelete(path);
            removed = true;
        }
        if (removed) Removed();
        return removed;
    }

    /// <summary>
    /// Whether a slice file Gamestash didn't write itself (an imported LanCache file) may be deleted when its
    /// slice goes. The LanCache import sets this once it has completed, for files inside its folder only;
    /// until then such files are left where they are. Called under the commit lock: must be cheap.
    /// </summary>
    public Func<string, bool> OwnsForeignFile { get; set; } = _ => false;

    /// <summary>
    /// For the LanCache import: runs <paramref name="write"/> in one transaction under the same lock as
    /// <see cref="Commit"/>, so imported rows never race live downloads. It returns the bytes it added to
    /// cache_slices, which keeps <see cref="UsedBytes"/> right without recounting.
    /// </summary>
    public void Import(Func<Microsoft.Data.Sqlite.SqliteConnection, System.Data.IDbTransaction, long> write)
    {
        lock (_commit)
        {
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            var added = write(c, tx);
            tx.Commit();
            Interlocked.Add(ref _used, added);
        }
        _changes.Storage();
    }

    /// <summary>
    /// Deletes whole objects with their files. Returns the bytes freed. When <paramref name="maxLastAccess"/>
    /// is set, objects accessed more recently than that unix timestamp are skipped.
    /// </summary>
    public long Delete(IEnumerable<long> objectIds, long? maxLastAccess = null, CancellationToken ct = default)
    {
        long freed = 0;
        var any = false;
        foreach (var chunk in objectIds.Chunk(200))
        {
            if (ct.IsCancellationRequested) break;
            var toDelete = new List<string>();
            long chunkFreed = 0;
            var chunkAny = false;
            lock (_commit)
            {
                long dropped = 0;
                long droppedOwn = 0;
                using var c = _db.Open();
                using var tx = c.BeginTransaction();
                foreach (var id in chunk)
                {
                    var o = c.QuerySingleOrDefault<(string Service, long Stored, long LastAccess)>(
                        "SELECT service, stored_bytes, last_access FROM cache_objects WHERE id = @id", new { id }, tx);
                    if (o == default) continue;
                    if (maxLastAccess is { } max && o.LastAccess > max) continue;
                    var (d, dOwn) = DeleteSlices(c, tx, id, o.Service, toDelete);
                    dropped += d;
                    droppedOwn += dOwn;
                    c.Execute("DELETE FROM cache_objects WHERE id = @id", new { id }, tx);
                    chunkFreed += o.Stored;
                    chunkAny = true;
                }
                tx.Commit();
                Interlocked.Add(ref _used, -dropped);
                Interlocked.Add(ref _ownUsed, -droppedOwn);
            }
            // unlink files outside the commit lock so live downloads never stall on HDD/NAS deletes
            foreach (var f in toDelete) TryDelete(f);
            freed += chunkFreed;
            if (chunkAny) any = true;
        }
        if (any) Removed();
        return freed;
    }

    private (long Total, long Own) DeleteSlices(Microsoft.Data.Sqlite.SqliteConnection c, System.Data.IDbTransaction tx, long id, string service, List<string> toDelete)
    {
        long total = 0;
        long own = 0;
        foreach (var s in c.Query<(long Idx, string? File, long Size)>("SELECT idx, file, size FROM cache_slices WHERE object_id = @id", new { id }, tx))
        {
            total += s.Size;
            if (s.File is null)
            {
                own += s.Size;
                toDelete.Add(PathOf(service, id, s.Idx));
            }
            // imported slices: their files go too, once the import has made them Gamestash's (see OwnsForeignFile)
            else if (OwnsForeignFile(s.File)) toDelete.Add(s.File);
        }
        c.Execute("DELETE FROM cache_slices WHERE object_id = @id", new { id }, tx);
        c.Execute("UPDATE cache_objects SET stored_bytes = 0, slice_count = 0, total = NULL WHERE id = @id", new { id }, tx);
        return (total, own);
    }

    /// <summary>Where Gamestash keeps a slice of its own (imported slices name their file in the index).</summary>
    public string PathOf(string service, long id, long idx) =>
        Path.Combine(Root, service, (id & 0xff).ToString("x2"), ((id >> 8) & 0xff).ToString("x2"), $"{id}.{idx}");

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Per platform: how much is stored.</summary>
    public IReadOnlyList<(string Service, long Bytes, long Objects)> PerService()
    {
        using var c = _db.Open();
        return c.Query<(string, long, long)>(
            "SELECT service, SUM(stored_bytes), COUNT(*) FROM cache_objects WHERE stored_bytes > 0 GROUP BY service ORDER BY 2 DESC").AsList();
    }

    // ------------------------------------------------------------------ background: access times, space
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), _time);
        var tick = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (DatabaseCorrupt) continue;
            try
            {
                FlushTouched();
                MakeRoom(stoppingToken, RecentGrace);
                if (++tick % 20 == 0) CleanStaleTemps(StaleTempAge);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // the disk away for a moment, the database busy: the next round tries again
                CheckForCorruption(e);
                _log.LogWarning(e, "Cache maintenance failed");
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (DatabaseCorrupt) return;
        try
        {
            FlushTouched();
        }
        catch (Exception e)
        {
            CheckForCorruption(e);
            _log.LogWarning(e, "Could not flush access times on shutdown");
        }
    }

    /// <summary>Writes buffered access times to SQLite; removes entries only after commit succeeds.</summary>
    public void FlushTouched()
    {
        if (_touched.IsEmpty) return;
        var batch = _touched.ToArray();
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        foreach (var (id, at) in batch)
            c.Execute("UPDATE cache_objects SET last_access = MAX(last_access, @at) WHERE id = @id", new { id, at }, tx);
        tx.Commit();
        foreach (var (id, at) in batch)
            _touched.TryRemove(KeyValuePair.Create(id, at));
    }

    /// <summary>Deletes abandoned temp files older than <paramref name="maxAge"/> that are not actively held.</summary>
    internal void CleanStaleTemps(TimeSpan maxAge)
    {
        if (!Directory.Exists(TempDir)) return;
        var cutoff = _time.GetUtcNow().UtcDateTime - maxAge;
        try
        {
            foreach (var file in Directory.EnumerateFiles(TempDir))
            {
                if (IsTempActive(file)) continue;
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Over the limit: the objects unused for the longest time go first.</summary>
    internal void MakeRoom(CancellationToken ct = default, TimeSpan? minAge = null)
    {
        var (diskTotal, diskFree) = Disk();
        var diskOwnLimit = DiskOwnLimitOf(diskTotal, diskFree);
        var maxBytes = MaxBytes;
        var overDisk = OwnUsedBytes > diskOwnLimit;
        var overMax = maxBytes > 0 && UsedBytes > maxBytes;
        if (!overDisk && !overMax) return;

        FlushTouched();
        var maxLastAccess = minAge is { } grace && grace > TimeSpan.Zero ? Now - (long)grace.TotalSeconds : (long?)null;
        long freed = 0;
        var evicted = new Dictionary<(string, string), Evicted>();

        // phase 1: cache disk low on free space -> only evict Gamestash's own slices on that disk (never Disk B imports)
        if (overDisk)
            freed += EvictUntil(() => OwnUsedBytes, (long)(diskOwnLimit * 0.97), ownOnly: true, maxLastAccess, evicted, ct);

        // phase 2: configured total cache size limit -> evict oldest across own + imported
        if (maxBytes > 0 && UsedBytes > maxBytes)
            freed += EvictUntil(() => UsedBytes, (long)(maxBytes * 0.97), ownOnly: false, maxLastAccess, evicted, ct);

        if (freed <= 0) return;
        var limit = LimitBytes;
        _log.LogInformation("Cache full: freed {Gb:F1} GB of the least recently used downloads", freed / 1e9);
        try
        {
            MadeRoom?.Invoke(evicted.Values.ToList());
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Recording what was removed failed");
        }

        // a full cache stays full: people hear about it once a day at most (the notifier also holds back repeats)
        if (freed > 0 && Now - Interlocked.Read(ref _fullNoticeAt) >= 86400)
        {
            Interlocked.Exchange(ref _fullNoticeAt, Now);
            var used = UsedBytes;
            _notifier.Notify(NoticeKind.CacheFull, t => t.CacheFull(freed, used, limit));
        }
    }

    private long EvictUntil(Func<long> current, long target, bool ownOnly, long? maxLastAccess,
        Dictionary<(string, string), Evicted> evicted, CancellationToken ct)
    {
        long totalFreed = 0;
        var sql = ownOnly
            ? """
              SELECT id, stored_bytes, slice_count, service, grp FROM cache_objects
              WHERE stored_bytes > 0
                AND (@maxLastAccess IS NULL OR last_access <= @maxLastAccess)
                AND EXISTS (SELECT 1 FROM cache_slices s WHERE s.object_id = cache_objects.id AND s.file IS NULL)
              ORDER BY last_access, id LIMIT 500
              """
            : """
              SELECT id, stored_bytes, slice_count, service, grp FROM cache_objects
              WHERE stored_bytes > 0
                AND (@maxLastAccess IS NULL OR last_access <= @maxLastAccess)
              ORDER BY last_access, id LIMIT 500
              """;
        while (!ct.IsCancellationRequested && current() > target)
        {
            List<(long Id, long Bytes, long Slices, string Service, string Group)> batch;
            using (var c = _db.Open())
                batch = c.Query<(long, long, long, string, string)>(sql, new { maxLastAccess }).AsList();
            if (batch.Count == 0) break;

            var over = current() - target;
            var pick = new List<long>();
            long pickedSlices = 0;
            foreach (var (id, bytes, slices, service, group) in batch)
            {
                if (pick.Count > 0 && pickedSlices + Math.Max(1, slices) > EvictBatchSlices) break;
                pick.Add(id);
                pickedSlices += Math.Max(1, slices);
                var e = evicted.GetValueOrDefault((service, group)) ?? new Evicted(service, group, 0, 0);
                evicted[(service, group)] = e with { Bytes = e.Bytes + bytes, Objects = e.Objects + 1 };
                over -= bytes;
                if (over <= 0) break;
            }
            if (pick.Count == 0) break;
            var removed = Delete(pick, maxLastAccess, ct);
            totalFreed += removed;
            if (removed <= 0) break;
        }
        return totalFreed;
    }
}
