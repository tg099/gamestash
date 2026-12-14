using System.Collections.Concurrent;
using System.Threading.Channels;
using Dapper;
using Gamestash.Data;
using Gamestash.Proxy;

namespace Gamestash.Manage;

/// <summary>A long-running piece of work on the cache, with progress the UI polls.</summary>
public sealed class StorageJob
{
    public long Id { get; init; }
    /// <summary>"delete", "tidy" (old versions), "speed", "integrity" or "clean" (integrity check that also removes stray files)</summary>
    public required string Kind { get; init; }
    public string? Service { get; init; }
    public IReadOnlyList<string>? Groups { get; init; }
    public string? GameId { get; init; }
    public long? UserId { get; init; }
    private readonly Lock _cancelLock = new();
    private bool _cancelDisposed;
    private volatile string _state = "queued";
    private volatile bool _waiting;
    private volatile string? _error;
    private volatile object? _result;

    /// <summary>queued, running, done, failed, cancelled</summary>
    public string State { get => _state; set => _state = value; }
    /// <summary>bytes deleted or read, slices checked</summary>
    public long Done;
    public long Total;
    public bool Waiting { get => _waiting; set => _waiting = value; }
    public string? Error { get => _error; set => _error = value; }
    public object? Result { get => _result; set => _result = value; }
    public long CreatedAt { get; init; }
    public long? StartedAt { get; set; }
    public long? FinishedAt { get; set; }
    internal CancellationTokenSource Cancel { get; } = new();
    internal Func<StorageJob, CancellationToken, Task<object?>> Work { get; init; } = null!;

    internal bool RequestCancel()
    {
        lock (_cancelLock)
        {
            if (_cancelDisposed || Finished) return false;
            Cancel.Cancel();
            return true;
        }
    }

    internal void DisposeCancel()
    {
        lock (_cancelLock)
        {
            if (_cancelDisposed) return;
            _cancelDisposed = true;
            Cancel.Dispose();
        }
    }

    public bool Finished => State is "done" or "failed" or "cancelled";

    public JobView View() => new(Id, Kind, State, Service, Groups?.Count, GameId, Interlocked.Read(ref Done), Interlocked.Read(ref Total),
        Waiting, Error, Result, CreatedAt, StartedAt, FinishedAt);
}

public sealed record JobView(long Id, string Kind, string State, string? Service, int? Groups, string? GameId, long Done, long Total,
    bool Waiting, string? Error, object? Result, long CreatedAt, long? StartedAt, long? FinishedAt);

/// <summary>
/// Runs deletes and disk checks in the background, one at a time per lane: deletes don't wait for a
/// half-hour speed check, and two checks never compete for the disk.
/// </summary>
public sealed class StorageJobs(
    Db db, CacheStore store, StorageIndex index, RemovalLog removals, SpeedCheck speed, IntegrityCheck integrity,
    Web.Changes changes, TimeProvider time, ILogger<StorageJobs> log) : BackgroundService
{
    /// <summary>Objects and slices per delete batch: small enough that the live cache never waits long for the index.</summary>
    internal const int BatchObjects = 64;
    internal const int BatchSlices = 512;

    private readonly Channel<StorageJob> _deletes = Channel.CreateUnbounded<StorageJob>();
    private readonly Channel<StorageJob> _checks = Channel.CreateUnbounded<StorageJob>();
    private readonly ConcurrentDictionary<long, StorageJob> _jobs = new();
    private long _nextId;

    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    public IReadOnlyList<StorageJob> List() => _jobs.Values.OrderByDescending(j => j.Id).ToList();

    public StorageJob? Get(long id) => _jobs.GetValueOrDefault(id);

    public bool CancelJob(long id) =>
        _jobs.TryGetValue(id, out var job) && job.RequestCancel();

    /// <summary>
    /// Deletes the selection in the background: null groups = the whole platform, null service = the whole
    /// cache (asked twice, the job already waiting or running answers).
    /// </summary>
    public StorageJob Delete(string? service, IReadOnlyList<string>? groups, string? gameId, long? userId) =>
        (service is null ? Same("delete", null, null) : null) ?? Enqueue(_deletes, new StorageJob
        {
            Id = Interlocked.Increment(ref _nextId), Kind = "delete", Service = service, Groups = groups, GameId = gameId, UserId = userId,
            CreatedAt = Now, Work = RunDelete,
        });

    /// <summary>Tidies up in the background (asked twice, the job already waiting or running answers).</summary>
    public StorageJob Tidy(long? userId, Func<StorageJob, CancellationToken, Task<object?>> work) =>
        Same("tidy", null, null) ?? Enqueue(_deletes, new StorageJob
        {
            Id = Interlocked.Increment(ref _nextId), Kind = "tidy", UserId = userId, CreatedAt = Now, Work = work,
        });

    /// <summary>Measures how fast the groups read from disk (null service = every group).</summary>
    public StorageJob Speed(string? service, IReadOnlyList<string>? groups) =>
        Same("speed", service, groups) ?? Enqueue(_checks, new StorageJob
        {
            Id = Interlocked.Increment(ref _nextId), Kind = "speed", Service = service, Groups = groups, CreatedAt = Now,
            Work = (job, ct) => speed.RunAsync(job, ct),
        });

    public StorageJob Integrity(bool clean) =>
        Same(clean ? "clean" : "integrity", null, null) ?? Enqueue(_checks, new StorageJob
        {
            Id = Interlocked.Increment(ref _nextId), Kind = clean ? "clean" : "integrity", CreatedAt = Now,
            Work = async (job, ct) => await integrity.RunAsync(job, clean, ct),
        });

    /// <summary>The same check asked for twice: the one already waiting or running answers.</summary>
    private StorageJob? Same(string kind, string? service, IReadOnlyList<string>? groups) =>
        _jobs.Values.FirstOrDefault(j => !j.Finished && j.Kind == kind && j.Service == service
            && (j.Groups ?? []).SequenceEqual(groups ?? []));

    private StorageJob Enqueue(Channel<StorageJob> lane, StorageJob job)
    {
        _jobs[job.Id] = job;
        // finished jobs are kept a while for the UI, then forgotten
        foreach (var old in _jobs.Values.Where(j => j.Finished).OrderByDescending(j => j.Id).Skip(20)) _jobs.TryRemove(old.Id, out _);
        lane.Writer.TryWrite(job);
        // open storage pages show it running, wherever it was started
        changes.Storage();
        return job;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Worker(_deletes, stoppingToken), Worker(_checks, stoppingToken));

    private async Task Worker(Channel<StorageJob> lane, CancellationToken stop)
    {
        try
        {
            await foreach (var job in lane.Reader.ReadAllAsync(stop))
                await RunAsync(job, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // shutting down
        }
    }

    /// <summary>Runs one job to its end.</summary>
    internal async Task RunAsync(StorageJob job, CancellationToken stop)
    {
        if (job.Finished || job.State == "running") return;
        if (job.Cancel.IsCancellationRequested)
        {
            Finish(job, "cancelled");
            return;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, job.Cancel.Token);
        job.State = "running";
        job.StartedAt = Now;
        try
        {
            job.Result = await job.Work(job, linked.Token);
            Finish(job, "done");
        }
        catch (OperationCanceledException) when (job.Cancel.IsCancellationRequested || stop.IsCancellationRequested)
        {
            Finish(job, "cancelled");
        }
        catch (Exception e)
        {
            // whatever it was (also a timeout's cancellation): the job ends as failed and the lane goes on;
            // an exception escaping here would stop the lane's worker for good, and with it the whole service
            log.LogWarning(e, "Storage job {Kind} failed", job.Kind);
            job.Error = e.Message;
            Finish(job, "failed");
        }
    }

    private void Finish(StorageJob job, string state)
    {
        job.State = state;
        job.Waiting = false;
        job.FinishedAt = Now;
        job.DisposeCancel();
        changes.Storage();
    }

    /// <summary>
    /// Deletes group by group in small batches through <see cref="CacheStore.Delete"/> (which keeps the
    /// accounting right) and pauses briefly between batches, so slices arriving for PCs are never held up.
    /// </summary>
    private async Task<object?> RunDelete(StorageJob job, CancellationToken ct)
    {
        List<(string Service, string Group, long Bytes)> groups;
        using (var c = db.Open())
        {
            groups = job.Service is null
                ? c.Query<(string, string, long)>("SELECT service, grp, COALESCE(SUM(stored_bytes), 0) FROM cache_objects GROUP BY service, grp").AsList()
                : job.Groups is null
                    ? c.Query<(string, string, long)>("SELECT service, grp, COALESCE(SUM(stored_bytes), 0) FROM cache_objects WHERE service = @service GROUP BY grp",
                        new { service = job.Service }).AsList()
                    : job.Groups.Chunk(500).SelectMany(chunk => c.Query<(string, string, long)>(
                        "SELECT service, grp, COALESCE(SUM(stored_bytes), 0) FROM cache_objects WHERE service = @service AND grp IN @chunk GROUP BY grp",
                        new { service = job.Service, chunk })).AsList();
        }
        Interlocked.Exchange(ref job.Total, groups.Sum(g => g.Bytes));
        long freedAll = 0, objectsAll = 0;
        try
        {
            foreach (var (service, group, _) in groups)
            {
                List<(long Id, long Slices)> objects;
                using (var c = db.Open())
                    objects = c.Query<(long, long)>("SELECT id, slice_count FROM cache_objects WHERE service = @service AND grp = @group ORDER BY id", new { service, group }).AsList();
                var (freed, count) = await DeleteGroupAsync(job, service, group, objects, "manual", ct);
                freedAll += freed;
                objectsAll += count;
            }
        }
        finally
        {
            index.Invalidate();
        }
        log.LogInformation("Deleted {Gb:F1} GB of {Service} ({Groups} groups)", freedAll / 1e9, job.Service ?? "every platform", groups.Count);
        return new { Freed = freedAll, Objects = objectsAll };
    }

    /// <summary>
    /// Deletes objects the platforms named as old (<see cref="Games.IOldVersions"/>), in the same small
    /// batches as a delete, and notes each group in the history with <paramref name="reason"/>.
    /// </summary>
    internal async Task<(long Freed, long Objects)> DeleteObjectsAsync(StorageJob job, IEnumerable<Games.OldObjects> found, string reason, CancellationToken ct, long? maxLastAccess = null)
    {
        long freedAll = 0, objectsAll = 0;
        try
        {
            foreach (var g in found)
            {
                List<(long Id, long Slices)> objects = [];
                using (var c = db.Open())
                    foreach (var chunk in g.Ids.Chunk(500))
                        objects.AddRange(c.Query<(long, long)>("SELECT id, slice_count FROM cache_objects WHERE id IN @chunk", new { chunk }));
                var (freed, count) = await DeleteGroupAsync(job, g.Service, g.Group, objects, reason, ct, maxLastAccess);
                freedAll += freed;
                objectsAll += count;
            }
        }
        finally
        {
            index.Invalidate();
        }
        return (freedAll, objectsAll);
    }

    /// <summary>
    /// Deletes objects of one group in small batches through <see cref="CacheStore.Delete"/>, pausing briefly
    /// in between, and notes what went in the history (groups that only lost empty index entries aren't worth a line).
    /// </summary>
    private async Task<(long Freed, long Objects)> DeleteGroupAsync(StorageJob job, string service, string group, List<(long Id, long Slices)> objects, string reason, CancellationToken ct, long? maxLastAccess = null)
    {
        long freed = 0, count = 0;
        try
        {
            var batch = new List<long>(BatchObjects);
            long slices = 0;
            foreach (var (id, n) in objects)
            {
                batch.Add(id);
                slices += n;
                if (batch.Count < BatchObjects && slices < BatchSlices) continue;
                ct.ThrowIfCancellationRequested();
                freed += Flush(batch, job, maxLastAccess, ct);
                count += batch.Count;
                batch.Clear();
                slices = 0;
                await Task.Delay(2, ct);
            }
            if (batch.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                freed += Flush(batch, job, maxLastAccess, ct);
                count += batch.Count;
            }
        }
        finally
        {
            if (reason == "manual" || freed > 0) removals.Add([(service, group, freed, count)], reason, job.UserId);
            if (count > 0) ForgetSpeed(service, group);
        }
        return (freed, count);
    }

    private long Flush(List<long> batch, StorageJob job, long? maxLastAccess, CancellationToken ct)
    {
        if (maxLastAccess is not null) store.FlushTouched();
        var freed = store.Delete(batch, maxLastAccess, ct);
        Interlocked.Add(ref job.Done, freed);
        return freed;
    }

    private void ForgetSpeed(string service, string group)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM manage_speed WHERE service = @service AND grp = @group AND NOT EXISTS (SELECT 1 FROM cache_objects WHERE service = @service AND grp = @group)", new { service, group });
    }
}
