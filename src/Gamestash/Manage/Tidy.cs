using Dapper;
using Gamestash.Data;
using Gamestash.Games;
using Gamestash.Prefill;
using Gamestash.Proxy;

namespace Gamestash.Manage;

/// <summary>Whether tidying up happens on its own.</summary>
public sealed record TidySettings
{
    public bool Auto { get; init; } = true;
}

/// <summary>How the last tidy-up went. <paramref name="Freed"/>: bytes of the cache; <paramref name="Other"/>: manifests and the like.</summary>
public sealed record TidyResult(long At, long Freed, long Objects, int Groups, long Other, bool Auto);

/// <summary>
/// Tidying up on its own: what only earlier versions of games needed (each platform names its own through
/// <see cref="IOldVersions"/>), index entries without data, and the platforms' leftovers of those
/// versions. Runs once a day and a few minutes after a download went through. What a PC read in the last
/// days always stays, old version or not: someone may still be installing it.
/// </summary>
public sealed class Tidy : BackgroundService
{
    public const string SettingsKey = "manage.tidy";
    public const string LastKey = "manage.tidy_last";

    /// <summary>What a PC read this recently is never tidied away.</summary>
    public const int GraceDays = 3;

    private static readonly TimeSpan Every = TimeSpan.FromHours(24);
    private static readonly TimeSpan AfterDownload = TimeSpan.FromMinutes(10);
    /// <summary>After a start, the platforms first connect and sync.</summary>
    private static readonly TimeSpan AfterStart = TimeSpan.FromMinutes(10);

    private readonly StorageJobs _jobs;
    private readonly CacheStore _store;
    private readonly IEnumerable<IOldVersions> _sources;
    private readonly Settings _settings;
    private readonly Db _db;
    private readonly TimeProvider _time;
    private readonly ILogger<Tidy> _log;
    private long _dueAt;

    public Tidy(StorageJobs jobs, CacheStore store, IEnumerable<IOldVersions> sources, Settings settings, Db db, IPrefillQueue queue, TimeProvider time, ILogger<Tidy> log)
    {
        _jobs = jobs;
        _store = store;
        _sources = sources;
        _settings = settings;
        _db = db;
        _time = time;
        _log = log;
        // an update went through: its predecessor's leftovers go a little later (later downloads push it back)
        queue.JobFinished += job =>
        {
            if (job.State == JobStates.Done) Interlocked.Exchange(ref _dueAt, Now + (long)AfterDownload.TotalSeconds);
        };
    }

    private long Now => _time.GetUtcNow().ToUnixTimeSeconds();

    public TidySettings Current => _settings.Get<TidySettings>(SettingsKey) ?? new TidySettings();

    public void Set(TidySettings s) => _settings.Set(SettingsKey, s);

    public TidyResult? Last => _settings.Get<TidyResult>(LastKey);

    /// <summary>Tidies up now, in the background; <paramref name="userId"/> null when it starts on its own.</summary>
    public StorageJob Start(long? userId) => _jobs.Tidy(userId, (job, ct) => RunAsync(job, userId is null, ct));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = Now;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), _time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (!_db.Corrupt && Due(started)) Start(null);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                _log.LogWarning(e, "Tidy schedule failed");
            }
        }
    }

    private bool Due(long started)
    {
        if (!Current.Auto) return false;
        var now = Now;
        var due = Interlocked.Read(ref _dueAt);
        if (due > 0 && now >= due)
        {
            Interlocked.CompareExchange(ref _dueAt, 0, due);
            return true;
        }
        return now - started >= AfterStart.TotalSeconds && now - (Last?.At ?? 0) >= Every.TotalSeconds;
    }

    internal async Task<object?> RunAsync(StorageJob job, bool auto, CancellationToken ct)
    {
        _store.FlushTouched();
        var now = Now;
        var unusedSince = now - GraceDays * 86400L;
        var found = new List<OldObjects>();
        foreach (var source in _sources)
        {
            try
            {
                found.AddRange(await source.FindAsync(unusedSince, ct));
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(e, "Looking for old versions in {Source} failed", source.GetType().Name);
            }
        }
        found.AddRange(EmptyEntries(unusedSince, found));
        Interlocked.Exchange(ref job.Total, found.Sum(f => f.Bytes));

        var (freed, objects) = await _jobs.DeleteObjectsAsync(job, found, "old", ct, maxLastAccess: unusedSince - 1);

        long other = 0;
        foreach (var source in _sources)
        {
            try
            {
                other += await source.AfterAsync(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(e, "Tidying up after {Source} failed", source.GetType().Name);
            }
        }
        var result = new TidyResult(now, freed, objects, found.Count(f => f.Bytes > 0), other, auto);
        _settings.Set(LastKey, result);
        if (freed + other > 0)
            _log.LogInformation("Tidied up: {Gb:F2} GB of old versions ({Objects} files in {Groups} groups), {Mb:F0} MB of manifests",
                freed / 1e9, objects, result.Groups, other / 1e6);
        return result;
    }

    /// <summary>Index entries whose data is gone (every slice lost or replaced) and that nobody read for days: only clutter.</summary>
    private IEnumerable<OldObjects> EmptyEntries(long unusedSince, List<OldObjects> found)
    {
        var taken = found.SelectMany(f => f.Ids).ToHashSet();
        using var c = _db.Open();
        return c.Query<(long Id, string Service, string Group)>(
                "SELECT id, service, grp FROM cache_objects WHERE stored_bytes = 0 AND slice_count = 0 AND last_access < @unusedSince",
                new { unusedSince })
            .Where(r => !taken.Contains(r.Id))
            .GroupBy(r => (r.Service, r.Group))
            .Select(g => new OldObjects(g.Key.Service, g.Key.Group, g.Select(r => r.Id).ToList(), 0))
            .ToList();
    }
}
