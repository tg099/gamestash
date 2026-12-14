using System.Collections.Concurrent;
using Dapper;
using Gamestash.Data;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Steam;
using Gamestash.Web;

namespace Gamestash.Platforms;

/// <summary>
/// Everything about one game's current version on Epic, Battle.net & co.: the plan (what a PC
/// downloads), how much of it is cached, and handing what is missing to the prefill engine.
/// </summary>
public sealed class PlatformLoader(
    IEnumerable<IGamePlatform> platforms,
    PlatformStore store,
    PlanHistory history,
    Db db,
    CacheStore cache,
    IPrefillQueue queue,
    TimeProvider time,
    ILogger<PlatformLoader> log)
{
    private static readonly TimeSpan PlanFresh = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, IGamePlatform> _platforms = platforms.ToDictionary(p => p.Service);
    private readonly ConcurrentDictionary<(string, string), (DateTimeOffset At, string Key, PlatformPlan Plan)> _plans = new();
    private readonly ConcurrentDictionary<long, string> _jobVersions = new();
    private readonly ConcurrentDictionary<(string, string), int> _staging = new();
    private readonly SemaphoreSlim _loading = new(1, 1);
    private (long At, Dictionary<(string, string), long> Bytes) _groupBytes = (0, []);
    private readonly Lock _gate = new();

    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    public IReadOnlyCollection<IGamePlatform> All => _platforms.Values;

    public IGamePlatform Platform(string service) => _platforms.GetValueOrDefault(service) ?? throw ApiException.NotFound();

    public PlatformSettings SettingsOf(string service, PlatformGameRow? row) =>
        PlatformSettings.Of(store.Defaults(service), PlatformStore.OverrideOf(row));

    public PlatformGameRow Row(string service, string id) => store.Game(service, id) ?? throw ApiException.NotFound();

    /// <summary>The last plan made for this game's current version and choices, if any (for the sheet's options).</summary>
    public PlatformPlan? KnownPlan(PlatformGameRow row)
    {
        var key = PlanKey(row);
        return _plans.TryGetValue((row.Service, row.GameId), out var p) && p.Key == key ? p.Plan : null;
    }

    private string PlanKey(PlatformGameRow row) =>
        $"{row.Version}|{string.Join(',', SettingsOf(row.Service, row).Choices ?? [])}";

    public async Task<PlatformPlan> PlanAsync(PlatformGameRow row, bool fresh, CancellationToken ct)
    {
        var key = PlanKey(row);
        if (!fresh && _plans.TryGetValue((row.Service, row.GameId), out var known) && known.Key == key && time.GetUtcNow() - known.At < PlanFresh)
            return known.Plan;
        var platform = Platform(row.Service);
        PlatformPlan plan;
        try
        {
            plan = await platform.PlanAsync(PlatformStore.TitleOf(row), SettingsOf(row.Service, row).Choices, ct);
        }
        catch (Exception e) when (e is HttpRequestException or CacheFileException or InvalidDataException or System.Text.Json.JsonException or TaskCanceledException or UpstreamException && !ct.IsCancellationRequested)
        {
            log.LogInformation("Plan for {Service} {Game} failed: {Message}", row.Service, row.GameId, e.Message);
            throw ApiException.Conflict("platform_unreachable");
        }
        _plans[(row.Service, row.GameId)] = (time.GetUtcNow(), key, plan);
        if (plan.Groups.Count > 0) store.SetGroups(row.Service, row.GameId, plan.Groups);
        // what the sheet shows (languages, parts) stays known for this version, whatever is chosen later
        if (plan.Complete) store.SetPlanInfo(row.Service, row.GameId, new PlanInfo(plan.Version, plan.Options, plan.Parts));
        // where games share folders, tidying up later needs to know what this version was made of
        if (plan.Complete && platform.SharedGroups) history.Record(row.Service, row.GameId, plan);
        return plan;
    }

    // ------------------------------------------------------------------ the cache comparison
    /// <summary>What of the plan is in the cache, and the files (or parts of files) still missing.</summary>
    public (PlatformState State, List<PrefillItem> Missing) Diff(string ident, PlatformPlan plan)
    {
        using var c = db.Open();
        var objects = new Dictionary<string, (long Id, long? Total, long Stored)>(StringComparer.Ordinal);
        void Take(IEnumerable<(long Id, string Uri, long? Total, long Stored)> rows)
        {
            foreach (var r in rows) objects[r.Uri] = (r.Id, r.Total, r.Stored);
        }
        if (plan.Groups.Count > 0)
            foreach (var chunk in plan.Groups.Chunk(200))
                Take(c.Query<(long, string, long?, long)>(
                    "SELECT id, uri, total, stored_bytes FROM cache_objects WHERE ident = @ident AND grp IN @chunk", new { ident, chunk }));
        else
            foreach (var chunk in plan.Items.Select(i => CacheFiles.UriOf(i.Path)).Distinct().Chunk(500))
                Take(c.Query<(long, string, long?, long)>(
                    "SELECT id, uri, total, stored_bytes FROM cache_objects WHERE ident = @ident AND uri IN @chunk", new { ident, chunk }));

        long total = 0, cached = 0;
        var missing = new List<PrefillItem>();
        foreach (var item in plan.Items)
        {
            total += item.Size;
            var found = objects.TryGetValue(CacheFiles.UriOf(item.Path), out var o);
            if (item.Slices is null)
            {
                if (found && o.Total is { } t && o.Stored >= t) cached += item.Size;
                else
                {
                    if (found) cached += Math.Min(item.Size, o.Stored);
                    missing.Add(item);
                }
                continue;
            }
            var wanted = SliceSpec.Parse(item.Slices).ToList();
            if (wanted.Count == 0) continue;
            var have = found ? c.Query<long>("SELECT idx FROM cache_slices WHERE object_id = @Id", new { o.Id }).ToHashSet() : [];
            var lacking = wanted.Where(i => !have.Contains(i)).ToList();
            if (lacking.Count == 0)
            {
                cached += item.Size;
                continue;
            }
            var done = (long)((double)item.Size / wanted.Count * (wanted.Count - lacking.Count));
            cached += done;
            missing.Add(item with { Slices = SliceSpec.Format(lacking), Size = Math.Max(0, item.Size - done) });
        }
        return (new PlatformState(plan.Version, total, Math.Min(cached, total), true, Now), missing);
    }

    /// <summary>Counts again what of the known plan is cached, without the line. False if no complete plan is at hand.</summary>
    public bool Recount(PlatformGameRow row)
    {
        if (KnownPlan(row) is not { Complete: true } plan) return false;
        var (state, _) = Diff(row.Service, plan);
        store.SetChecked(row.Service, row.GameId, state);
        return true;
    }

    /// <summary>Bytes the game's cache groups hold (kept for a minute).</summary>
    public long BytesOf(PlatformGameRow row)
    {
        var groups = GroupBytes();
        return PlatformStore.GroupsOf(row).Sum(g => groups.GetValueOrDefault((row.Service, g)));
    }

    /// <summary>Bytes in the cache per (platform, group), kept for a minute unless something left the cache since.</summary>
    private Dictionary<(string, string), long> GroupBytes()
    {
        var now = Now;
        lock (_gate)
        {
            if (now - _groupBytes.At < 60 && cache.RemovedAt < _groupBytes.At) return _groupBytes.Bytes;
            using var c = db.Open();
            var map = new Dictionary<(string, string), long>();
            foreach (var (svc, grp, bytes) in c.Query<(string, string, long)>(
                         "SELECT service, grp, SUM(stored_bytes) FROM cache_objects WHERE service IN @services GROUP BY service, grp",
                         new { services = _platforms.Keys.ToArray() }))
                map[(svc, grp)] = bytes;
            _groupBytes = (now, map);
            return map;
        }
    }

    /// <summary>
    /// Fast: the last exact check if it is for the current version and nothing left the cache since, else an
    /// estimate from the bytes per group.
    /// </summary>
    public PlatformState StateOf(PlatformGameRow row)
    {
        var last = PlatformStore.CheckedOf(row);
        var groups = GroupBytes();
        var bytes = PlatformStore.GroupsOf(row).Sum(g => groups.GetValueOrDefault((row.Service, g)));
        if (last is null) return new PlatformState(row.Version ?? "", 0, bytes, false, 0);
        if (last.Version == row.Version)
        {
            if (last.CheckedAt > cache.RemovedAt) return last;
            // something was deleted since the check: never more than then, nor more than the groups still hold
            return last with { Cached = Math.Min(last.Cached, Math.Min(last.Total, bytes)), Exact = false };
        }
        return new PlatformState(row.Version ?? "", last.Total, Math.Min(last.Total, bytes), false, last.CheckedAt);
    }

    /// <summary>Exact check: makes the plan (downloading manifests once), compares with the cache index.</summary>
    public async Task<(PlatformState State, List<PrefillItem> Missing, PlatformPlan Plan)> CheckAsync(string service, string id, CancellationToken ct)
    {
        var row = Row(service, id);
        var plan = await PlanAsync(row, fresh: true, ct);
        if (!plan.Complete)
        {
            // only a rough number until the index files are in: the size, and what the game's groups hold
            var est = new PlatformState(plan.Version, plan.Size, Math.Min(plan.Size, plan.Groups.Sum(g => GroupBytes().GetValueOrDefault((service, g)))), false, Now);
            store.SetChecked(service, id, est);
            return (est, plan.Items.ToList(), plan);
        }
        var (state, missing) = Diff(service, plan);
        store.SetChecked(service, id, state);
        return (state, missing, plan);
    }

    public async Task<PlatformPreview> PreviewAsync(string service, string id, CancellationToken ct)
    {
        var (state, missing, plan) = await CheckAsync(service, id, ct);
        var bytes = plan.Complete ? missing.Sum(m => m.Size) : state.Missing;
        return new PlatformPreview(bytes, state.Total, state.Cached, missing.Count, Finish(bytes), cache.LimitBytes - cache.UsedBytes - bytes, state.Exact, !plan.Complete);
    }

    internal string? JobVersion(long jobId) => _jobVersions.GetValueOrDefault(jobId);

    internal string? TakeJobVersion(long jobId) => _jobVersions.TryRemove(jobId, out var version) ? version : null;

    internal bool IsStaging(string service, string id) => _staging.GetValueOrDefault((service, id)) > 0;

    private long? Finish(long bytes) => bytes <= 0 ? Now : queue.EstimateFinish(bytes)?.ToUnixTimeSeconds();

    /// <summary>
    /// Queues what is missing of the current version. Returns the job id, or null if all is cached. A plan
    /// that first needs index files queues those; the watcher plans again once they are in.
    /// </summary>
    public async Task<(long? Job, bool Staged)> LoadAsync(string service, string id, PrefillReason reason, long? requestedBy, CancellationToken ct)
    {
        await _loading.WaitAsync(ct);
        try
        {
            var row = Row(service, id);
            var platform = Platform(service);
            var (state, missing, plan) = await CheckAsync(service, id, ct);
            if (plan.Complete && missing.Count == 0)
            {
                store.SetLoaded(service, id, plan.Version);
                store.SetStage(service, id, null);
                return (null, false);
            }
            var lastPlayed = row.LastPlayed is { } lp ? DateTimeOffset.FromUnixTimeSeconds(lp) : (DateTimeOffset?)null;
            var job = new PrefillJob(service, service, id, plan.Complete ? row.Name : $"{row.Name} · Verzeichnisse", reason,
                Rules.Priority(reason, lastPlayed, time.GetUtcNow()), requestedBy, platform.Headers, missing);
            if (!plan.Complete) _staging.AddOrUpdate((service, id), 1, (_, n) => n + 1);
            long jobId;
            try
            {
                try
                {
                    jobId = await queue.EnqueueAsync(job, ct);
                }
                catch (NotSupportedException)
                {
                    throw ApiException.Conflict("platform_no_engine");
                }
                if (plan.Complete)
                {
                    // Loaded is recorded only once the job actually completes without failed items (JobFinished).
                    _jobVersions[jobId] = plan.Version;
                    store.SetPending(service, id, null);
                    store.SetStage(service, id, null);
                }
                else store.SetStage(service, id, jobId);
                store.SetJob(service, id, jobId);
            }
            finally
            {
                if (!plan.Complete)
                    _staging.AddOrUpdate((service, id), 0, (_, n) => Math.Max(0, n - 1));
            }
            log.LogInformation("Queued {Service} {Name}: {Files} files, {Gb:F2} GB ({Reason}{Stage})", service, row.Name, missing.Count,
                missing.Sum(m => m.Size) / 1e9, reason, plan.Complete ? "" : ", index files first");
            return (jobId, !plan.Complete);
        }
        finally
        {
            _loading.Release();
        }
    }
}
