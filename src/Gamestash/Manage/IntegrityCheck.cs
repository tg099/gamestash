using System.Text.RegularExpressions;
using Dapper;
using Gamestash.Data;
using Gamestash.Proxy;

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

    private sealed record Row(long ObjectId, long Idx, long Size, string? File, long DataOffset, string Service);

    public async Task<IntegrityReport> RunAsync(StorageJob job, bool clean, CancellationToken ct)
    {
        long slices;
        using (var c = db.Open()) slices = c.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_slices");
        // two passes over about as many items: the index, then the files
        Interlocked.Exchange(ref job.Total, Math.Max(1, slices * 2));

        long checkedSlices = 0, missing = 0, missingBytes = 0, wrong = 0, wrongBytes = 0;
        long lastId = -1, lastIdx = -1;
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
                var own = r.File is null;
                var path = r.File ?? store.PathOf(r.Service, r.ObjectId, r.Idx);
                var fi = new FileInfo(path);
                if (!fi.Exists)
                {
                    store.Forget(r.ObjectId, r.Idx);
                    missing++;
                    missingBytes += r.Size;
                }
                else if (own ? fi.Length != r.Size : fi.Length < r.DataOffset + r.Size)
                {
                    store.Forget(r.ObjectId, r.Idx);
                    // a broken file of our own would otherwise linger as an orphan; imported files aren't ours to delete
                    if (own) TryDelete(path);
                    wrong++;
                    wrongBytes += r.Size;
                }
            }
            checkedSlices += rows.Count;
            Interlocked.Add(ref job.Done, rows.Count);
            (lastId, lastIdx) = (rows[^1].ObjectId, rows[^1].Idx);
            await Breathe(ct);
        }
        if (missing + wrong > 0)
        {
            index.Invalidate();
            log.LogWarning("Health check: {Missing} slices without file, {Wrong} with the wrong size; dropped from the index", missing, wrong);
        }

        var (orphans, orphanBytes) = await Orphans(job, clean, ct);
        var (temp, tempBytes) = Temp(clean);
        Interlocked.Exchange(ref job.Done, Interlocked.Read(ref job.Total));
        var report = new IntegrityReport(checkedSlices, missing, missingBytes, wrong, wrongBytes, orphans, orphanBytes, temp, tempBytes, clean,
            time.GetUtcNow().ToUnixTimeSeconds());
        settings.Set(ReportKey, report);
        return report;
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
                    var fi = new FileInfo(path);
                    if (!fi.Exists || fi.LastWriteTimeUtc > young) continue;
                    count++;
                    bytes += fi.Length;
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
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.LastWriteTimeUtc > stale) continue;
            count++;
            bytes += fi.Length;
            if (clean) TryDelete(path);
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
