using System.Buffers;
using System.Diagnostics;
using Dapper;
using Gamestash.Data;
using Gamestash.Proxy;

namespace Gamestash.Manage;

/// <summary>
/// How fast a group comes off the disk: its slice files are read one after another in index order, the
/// way a PC asks for them, and timed. A cached game has to leave the disk faster than the LAN can carry
/// it (2.5 Gbit/s ≈ 290 MB/s), also months later when its files are scattered between newer ones.
///
/// Honesty about the page cache: files read recently may come from RAM and look far too fast. The check
/// prefers files nobody asked for in the last hour and starts at a random place in the group, so a second
/// run doesn't read the same files again. When it can't avoid recently read files, the result says so.
///
/// Tiny groups aren't measured: a few KB or MB are read faster than the clock can tell apart from opening
/// the files, so the number would be noise. They also don't matter, the LAN carries them in a blink.
/// </summary>
public sealed class SpeedCheck(Db db, CacheStore store, StorageIndex index, DiskGate gate, TimeProvider time)
{
    /// <summary>What the LAN needs: 2.5 Gbit/s minus protocol overhead.</summary>
    public const double LanBytesPerSecond = 290_000_000;

    /// <summary>How much of a group is read at most; enough to get past the disk's and the OS's read-ahead.</summary>
    internal static long SampleBytes = 1L << 30;

    /// <summary>Groups smaller than this aren't measured: too little to read for a meaningful number.</summary>
    internal static long MinBytes = 64_000_000;

    private static readonly TimeSpan MaxPerGroup = TimeSpan.FromSeconds(20);
    private const long RecentSeconds = 3600;
    private const int ReadChunk = 256 * 1024;
    private const int GateCheckInterval = 4;

    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    public async Task<object?> RunAsync(StorageJob job, CancellationToken ct)
    {
        var all = index.Groups()
            .Where(g => job.Service is null || g.Service == job.Service)
            .Where(g => job.Groups is null || job.Groups.Contains(g.Group))
            .OrderByDescending(g => g.Bytes)
            .ToList();
        var groups = all.Where(g => g.Bytes >= MinBytes).ToList();
        var small = all.Count - groups.Count;
        // an older version measured tiny groups too; those numbers were noise
        foreach (var g in all.Skip(groups.Count)) Forget(g);
        Interlocked.Exchange(ref job.Total, groups.Sum(g => Math.Min(g.Bytes, SampleBytes)));
        var results = new List<object>();
        var slow = 0;
        foreach (var g in groups)
        {
            var before = Interlocked.Read(ref job.Done);
            SpeedResult? r;
            // a PC started downloading mid-measurement: the number is worthless, wait and measure again
            while (true)
            {
                await gate.WaitIdleAsync(job, ct);
                r = await MeasureAsync(g, job, ct);
                if (r is not null) break;
                Interlocked.Exchange(ref job.Done, before);
            }
            Interlocked.Exchange(ref job.Done, before + Math.Min(g.Bytes, SampleBytes));
            // most of it was gone from the disk and the rest read too quickly to say anything
            if (r.Bytes < MinBytes && r.Seconds < MaxPerGroup.TotalSeconds)
            {
                Forget(g);
                small++;
                continue;
            }
            Save(g, r);
            if (r.BytesPerSecond < LanBytesPerSecond) slow++;
            results.Add(new { g.Service, g.Group, Speed = r });
        }
        return new { Groups = results.Count, Slow = slow, Small = small, Results = results.Take(50) };
    }

    private sealed record Part(long Id, long Idx, long Size, string? File, long DataOffset, long LastAccess, string Service);

    /// <summary>Reads the sample asynchronously; null if PCs started downloading meanwhile.</summary>
    internal async Task<SpeedResult?> MeasureAsync(GroupStat g, StorageJob? job, CancellationToken ct)
    {
        var now = Now;
        List<Part> parts;
        long? lastMeasured;
        using (var c = db.Open())
        {
            parts = c.Query<Part>(
                """
                SELECT o.id AS Id, s.idx AS Idx, s.size AS Size, s.file AS File, s.data_offset AS DataOffset, o.last_access AS LastAccess, o.service AS Service
                FROM cache_objects o JOIN cache_slices s ON s.object_id = o.id
                WHERE o.service = @Service AND o.grp = @Group ORDER BY o.id, s.idx
                """, g).AsList();
            lastMeasured = c.ExecuteScalar<long?>("SELECT measured_at FROM manage_speed WHERE service = @Service AND grp = @Group", g);
        }
        var want = Math.Min(SampleBytes, parts.Sum(p => p.Size));
        var cold = parts.Where(p => p.LastAccess < now - RecentSeconds).ToList();
        var coldBytes = cold.Sum(p => p.Size);
        var maybeCached = lastMeasured > now - RecentSeconds;
        var pick = cold;
        if (coldBytes < want)
        {
            pick = parts;
            maybeCached = true;
        }
        // a random window in index order, so repeated checks of a big group read different files
        var total = pick.Sum(p => p.Size);
        var start = 0;
        if (total > want)
        {
            long skip = Random.Shared.NextInt64(total - want + 1), acc = 0;
            while (start < pick.Count && acc + pick[start].Size <= skip) acc += pick[start++].Size;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(ReadChunk);
        try
        {
            long read = 0;
            var watch = Stopwatch.StartNew();
            for (var i = start; i < pick.Count && read < want && watch.Elapsed < MaxPerGroup; i++)
            {
                ct.ThrowIfCancellationRequested();
                if ((i - start) % GateCheckInterval == 0 && gate.Busy) return null;
                var p = pick[i];
                var n = await ReadSliceAsync(p.File ?? store.PathOf(p.Service, p.Id, p.Idx), p.DataOffset, p.Size, buffer, ct);
                read += n;
                if (job is not null) Interlocked.Add(ref job.Done, n);
            }
            watch.Stop();
            return new SpeedResult(read, watch.Elapsed.TotalSeconds, maybeCached, now);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<long> ReadSliceAsync(string path, long offset, long size, byte[] buffer, CancellationToken ct)
    {
        try
        {
            await using var fs = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 0,
                Options = FileOptions.SequentialScan | FileOptions.Asynchronous,
            });
            if (offset > 0) fs.Position = offset;
            long done = 0;
            while (done < size)
            {
                var n = await fs.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, size - done)), ct);
                if (n == 0) break;
                done += n;
            }
            return done;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // gone: the health check deals with that, the speed check just skips it
            return 0;
        }
    }

    private void Forget(GroupStat g)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM manage_speed WHERE service = @Service AND grp = @Group", g);
    }

    private void Save(GroupStat g, SpeedResult r)
    {
        using var c = db.Open();
        c.Execute(
            """
            INSERT INTO manage_speed (service, grp, bytes, seconds, maybe_cached, measured_at) VALUES (@Service, @Group, @bytes, @seconds, @cached, @at)
            ON CONFLICT(service, grp) DO UPDATE SET bytes = excluded.bytes, seconds = excluded.seconds, maybe_cached = excluded.maybe_cached, measured_at = excluded.measured_at
            """, new { g.Service, g.Group, bytes = r.Bytes, seconds = r.Seconds, cached = r.MaybeCached, at = r.MeasuredAt });
    }
}
