using System.Text.RegularExpressions;
using Dapper;
using Gamestash.Data;
using Gamestash.Proxy;
using Gamestash.Web;

namespace Gamestash.Manage;

/// <summary>What a health check found (and fixed).</summary>
public sealed record IntegrityReport(
    long CheckedSlices, long Missing, long MissingBytes, long WrongSize, long WrongSizeBytes,
    long Orphans, long OrphanBytes, long TempFiles, long TempBytes, bool Cleaned, long FinishedAt);

/// <summary>
/// Index and disk agree? Slices whose file is gone or has the wrong size are dropped from the index right
/// away (the bytes are lost either way; the next request loads them again instead of failing). Files in
/// the cache folder the index doesn't know, and leftovers in the temp folder, are only counted; removing
/// them is a second, explicit step ("clean").
/// </summary>
public sealed partial class IntegrityCheck(Db db, CacheStore store, StorageIndex index, Settings settings, DiskGate gate, TimeProvider time, ILogger<IntegrityCheck> log)
{
    public const string ReportKey = "manage.integrity";
    private const int Page = 2000;

    /// <summary>Files younger than this may belong to a slice being moved into place right now: never touched.</summary>
    private static readonly TimeSpan Young = TimeSpan.FromMinutes(10);

    /// <summary>Temp files older than this belong to no running download any more.</summary>
    private static readonly TimeSpan StaleTemp = TimeSpan.FromHours(1);

    [GeneratedRegex(@"^(\d+)\.(\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex SliceName();

    [GeneratedRegex(@"^[0-9a-f]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex Bucket();

    public IntegrityReport? Last => settings.Get<IntegrityReport>(ReportKey);

    /// <summary>
    /// This many slices in a row without their file, or every one of them, and the check stops without dropping
    /// them: that is no longer a file lost here and there but a disk or folder that isn't there (not mounted,
    /// mapped to another path). Dropping them would forget a cache that is only out of reach.
    /// </summary>
    internal const int MissingRun = 1000;

    /// <summary>The error a stopped check ends with; the UI explains it.</summary>
    public const string DiskMissing = "integrity_disk_missing";

    private sealed record Row(long ObjectId, long Idx, long Size, string? File, long DataOffset, string Service);

    /// <summary>Slices without their file, dropped only once a file of the same kind turns up after them.</summary>
    private sealed class Lost
    {
        public readonly List<Row> Pending = [];
        public long Checked;
    }

    public async Task<IntegrityReport> RunAsync(StorageJob job, bool clean, CancellationToken ct)
    {
        // the cache folder itself is gone (disk not mounted): every slice would look lost, nothing is touched
        if (!Directory.Exists(store.Root)) throw ApiException.Conflict(DiskMissing);
        long slices;
        using (var c = db.Open()) slices = c.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_slices");
        // two passes over about as many items: the index, then the files
        Interlocked.Exchange(ref job.Total, Math.Max(1, slices * 2));

        long checkedSlices = 0, missing = 0, missingBytes = 0, wrong = 0, wrongBytes = 0;
        long lastId = -1, lastIdx = -1;
        // Gamestash's own files and imported LanCache files live on different folders, maybe different disks:
        // counted apart, so one being out of reach isn't hidden by the other being fine
        var own = new Lost();
        var foreign = new Lost();
        void Drop(Lost lost)
        {
            foreach (var r in lost.Pending)
            {
                if (store.CheckAndForgetSlice(r.ObjectId, r.Idx, r.Size, deleteFile: false))
                {
                    missing++;
                    missingBytes += r.Size;
                }
            }
            lost.Pending.Clear();
        }
        void RecordMissing(Lost lost, Row r)
        {
            lost.Pending.Add(r);
            if (lost.Pending.Count < MissingRun) return;
            PruneDeletedFromDb(lost);
            if (lost.Pending.Count >= MissingRun) throw Unreachable(lost.Pending.Count);
        }
        try
        {
            while (true)
            {
                List<Row> rows;
                using (var c = db.Open())
                    rows = c.Query<Row>(
                        """
                        SELECT s.object_id AS ObjectId, s.idx AS Idx, s.size AS Size, s.file AS File, s.data_offset AS DataOffset, o.service AS Service
                        FROM cache_slices s JOIN cache_objects o ON o.id = s.object_id
                        WHERE (s.object_id, s.idx) > (@lastId, @lastIdx) ORDER BY s.object_id, s.idx LIMIT @Page
                        """, new { lastId, lastIdx, Page }).AsList();
                if (rows.Count == 0) break;
                foreach (var r in rows)
                {
                    var mine = r.File is null;
                    var lost = mine ? own : foreign;
                    lost.Checked++;
                    var path = r.File ?? store.PathOf(r.Service, r.ObjectId, r.Idx);
                    long fileLength;
                    try
                    {
                        var fi = new FileInfo(path);
                        if (!fi.Exists)
                        {
                            RecordMissing(lost, r);
                            continue;
                        }
                        fileLength = fi.Length;
                    }
                    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                    {
                        RecordMissing(lost, r);
                        continue;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }
                    // a file is there: the ones missing before it really are lost
                    Drop(lost);
                    if (mine ? fileLength != r.Size : fileLength < r.DataOffset + r.Size)
                    {
                        // a broken file of our own would otherwise linger as an orphan; imported files aren't ours to delete
                        if (store.CheckAndForgetSlice(r.ObjectId, r.Idx, r.Size, deleteFile: mine))
                        {
                            wrong++;
                            wrongBytes += r.Size;
                        }
                    }
                }
                checkedSlices += rows.Count;
                Interlocked.Add(ref job.Done, rows.Count);
                (lastId, lastIdx) = (rows[^1].ObjectId, rows[^1].Idx);
                await Breathe(ct);
            }
            // not one file of a kind there (a small cache whose disk isn't mounted): out of reach, not lost
            foreach (var lost in new[] { own, foreign })
            {
                PruneDeletedFromDb(lost);
                if (lost.Pending.Count >= 10 && lost.Pending.Count == lost.Checked) throw Unreachable(lost.Pending.Count);
            }
            Drop(own);
            Drop(foreign);
        }
        finally
        {
            if (missing + wrong > 0)
            {
                index.Invalidate();
                log.LogWarning("Health check: {Missing} slices without file, {Wrong} with the wrong size; dropped from the index", missing, wrong);
            }
        }

        var (orphans, orphanBytes) = await Orphans(job, clean, ct);
        var (temp, tempBytes) = Temp(clean);
        Interlocked.Exchange(ref job.Done, Interlocked.Read(ref job.Total));
        var report = new IntegrityReport(checkedSlices, missing, missingBytes, wrong, wrongBytes, orphans, orphanBytes, temp, tempBytes, clean,
            time.GetUtcNow().ToUnixTimeSeconds());
        settings.Set(ReportKey, report);
        return report;
    }

    /// <summary>
    /// Drops rows from <paramref name="lost"/> that no longer exist in <c>cache_slices</c> (removed concurrently
    /// by a delete job or eviction) so they don't masquerade as a missing disk.
    /// </summary>
    private void PruneDeletedFromDb(Lost lost)
    {
        if (lost.Pending.Count == 0) return;
        var present = new HashSet<(long ObjectId, long Idx, long Size, string? File)>();
        using (var c = db.Open())
        {
            foreach (var chunk in lost.Pending.Select(r => r.ObjectId).Distinct().Chunk(500))
            {
                foreach (var row in c.Query<(long ObjectId, long Idx, long Size, string? File)>(
                    "SELECT object_id, idx, size, file FROM cache_slices WHERE object_id IN @chunk", new { chunk }))
                    present.Add(row);
            }
        }
        var removed = lost.Pending.RemoveAll(r => !present.Contains((r.ObjectId, r.Idx, r.Size, r.File)));
        lost.Checked = Math.Max(0, lost.Checked - removed);
    }

    private ApiException Unreachable(int run)
    {
        log.LogWarning("Health check stopped: {Count} slices in a row have no file. Is the cache disk (or the LanCache folder) mounted? Nothing was dropped.", run);
        return ApiException.Conflict(DiskMissing);
    }

    /// <summary>Stat calls are cheap, but millions of them still cost the disk: slower while PCs download.</summary>
    private async Task Breathe(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Task.Delay(gate.Busy ? 200 : 1, ct);
    }

    /// <summary>
    /// Files laid out like Gamestash's own ({service}/{xx}/{yy}/{id}.{idx}) that the index doesn't know. Only
    /// that exact layout counts, so files of anything else that shares the folder are never touched.
    /// </summary>
    private async Task<(long Count, long Bytes)> Orphans(StorageJob job, bool clean, CancellationToken ct)
    {
        long count = 0, bytes = 0, seen = 0;
        var young = time.GetUtcNow().UtcDateTime - Young;
        using var c = db.Open();
        foreach (var serviceDir in SafeDirs(store.Root))
        {
            var service = Path.GetFileName(serviceDir);
            if (service.StartsWith('.')) continue;
            foreach (var a in SafeDirs(serviceDir).Where(d => Bucket().IsMatch(Path.GetFileName(d))))
            foreach (var b in SafeDirs(a).Where(d => Bucket().IsMatch(Path.GetFileName(d))))
            {
                foreach (var path in SafeFiles(b))
                {
                    if (SliceName().Match(Path.GetFileName(path)) is not { Success: true } m) continue;
                    if (!long.TryParse(m.Groups[1].Value, out var id) || !long.TryParse(m.Groups[2].Value, out var idx)) continue;
                    if (store.PathOf(service, id, idx) != path) continue;
                    if (++seen % Page == 0)
                    {
                        Interlocked.Add(ref job.Done, Page);
                        await Breathe(ct);
                    }
                    if (Known(c, service, id, idx)) continue;
                    long len;
                    try
                    {
                        var fi = new FileInfo(path);
                        if (!fi.Exists || fi.LastWriteTimeUtc > young) continue;
                        len = fi.Length;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }
                    count++;
                    bytes += len;
                    // asked again right before deleting: a slice may have been committed since
                    if (clean && !Known(c, service, id, idx)) TryDelete(path);
                }
            }
        }
        return (count, bytes);
    }

    private static bool Known(Microsoft.Data.Sqlite.SqliteConnection c, string service, long id, long idx) =>
        c.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM cache_slices s JOIN cache_objects o ON o.id = s.object_id WHERE s.object_id = @id AND s.idx = @idx AND s.file IS NULL AND o.service = @service",
            new { id, idx, service }) > 0;

    private (long Count, long Bytes) Temp(bool clean)
    {
        long count = 0, bytes = 0;
        var stale = time.GetUtcNow().UtcDateTime - StaleTemp;
        foreach (var path in SafeFiles(store.TempDir))
        {
            if (store.IsTempActive(path)) continue;
            long len;
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.LastWriteTimeUtc > stale) continue;
                len = fi.Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            count++;
            bytes += len;
            if (clean && !store.IsTempActive(path)) TryDelete(path);
        }
        return (count, bytes);
    }

    private static IEnumerable<string> SafeDirs(string dir)
    {
        try { return Directory.Exists(dir) ? Directory.GetDirectories(dir) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<string> SafeFiles(string dir)
    {
        try { return Directory.Exists(dir) ? Directory.EnumerateFiles(dir) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
