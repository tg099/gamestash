using System.Collections.Concurrent;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Web;

namespace Gamestash.Steam;

/// <summary>What loading a game would mean right now.</summary>
public sealed record LoadPreview(long Download, long Total, long Cached, int MissingChunks, long? Finish, long FreeAfter, bool Exact);

/// <summary>
/// Everything about one game's current version: which depots, how much is cached, and handing the
/// missing chunks to the prefill engine as the URLs a Steam client would request.
/// </summary>
public sealed class GameLoader(
    SteamLibrary library,
    SteamStore store,
    SteamAccounts accounts,
    ManifestStore manifests,
    CacheCheck check,
    CdnRanking cdn,
    CacheStore cache,
    IPrefillQueue queue,
    TimeProvider time,
    ILogger<GameLoader> log)
{
    public static readonly KeyValuePair<string, string>[] Headers = [new("User-Agent", "Valve/Steam HTTP Client 1.0")];
    private readonly ConcurrentDictionary<uint, IReadOnlyDictionary<uint, ulong>> _activeVersions = new();
    private readonly ConcurrentDictionary<long, (uint AppId, IReadOnlyDictionary<uint, ulong> Version)> _queuedByJob = new();
    private readonly Lock _finishLock = new();
    private readonly HashSet<long> _handledJobs = [];
    private readonly Queue<long> _handledJobOrder = [];

    internal enum FinishOutcome { AlreadyHandled, Superseded, Succeeded, Failed }

    private void MarkJobHandledLocked(long jobId)
    {
        if (!_handledJobs.Add(jobId)) return;
        _handledJobOrder.Enqueue(jobId);
        while (_handledJobOrder.Count > 1024)
            _handledJobs.Remove(_handledJobOrder.Dequeue());
    }
    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    public GameSettings SettingsOf(uint appId) => GameSettings.Of(store.Defaults(), SteamStore.OverrideOf(store.Game(appId)));

    public IReadOnlyList<SelectedDepot> Selection(AppInfo app, GameSettings? s = null)
    {
        var snap = library.Current;
        return DepotSelector.Select(app, s ?? SettingsOf(app.AppId), snap.App, snap.OwnedDlcs(app), snap.LicensedDepots, snap.AppsWithLicensedDepots);
    }

    public static Dictionary<uint, ulong> VersionMap(IEnumerable<SelectedDepot> sel) => sel.ToDictionary(d => d.DepotId, d => d.Manifest.Gid);

    internal bool IsVersionActive(uint appId, IReadOnlyDictionary<uint, ulong> version) =>
        _activeVersions.TryGetValue(appId, out var active) && SameVersion(active, version);

    internal bool HasQueuedPriorVersion(uint appId) => _activeVersions.ContainsKey(appId);

    // A job can finish successfully even though a chunk was replaced during the download.
    // Only repair a verified gap in that download. Never undo a subsequent cache deletion,
    // and stop if a repeat download didn't reduce the number of missing chunks.
    internal bool NeedsRepair(GameRow row, JobRow job, IReadOnlyList<SelectedDepot> selection)
    {
        if (job.Id != row.LastJob || job.State != JobStates.Done || job.FinishedAt is not { } finished || finished <= cache.RemovedAt
            || job.Service != "steam" || job.GameId != row.AppId.ToString()) return false;
        var state = SteamStore.CheckedOf(row);
        return state is { Exact: true, Cached: > 0, Missing: > 0 } && state.CheckedAt >= finished
            && state.Chunks > state.CachedChunks && state.Chunks - state.CachedChunks < job.ItemsDone
            && state.Version == CacheCheck.VersionOf(selection);
    }

    internal bool OnJobFinished(FinishedJob job) => FinishJob(job, requireQueued: false) == FinishOutcome.Succeeded;

    internal FinishOutcome FinishJob(FinishedJob job, bool requireQueued)
    {
        if (job.Service != "steam" || !uint.TryParse(job.GameId, out var appId)) return FinishOutcome.Failed;
        lock (_finishLock)
        {
            if (_handledJobs.Contains(job.Id)) return FinishOutcome.AlreadyHandled;
            var row = store.Game(appId);
            if (row?.LastJob is { } last && last != job.Id)
            {
                _queuedByJob.TryRemove(job.Id, out _);
                return FinishOutcome.Superseded;
            }
            var hasQueued = _queuedByJob.TryGetValue(job.Id, out var queued);
            if (requireQueued && !hasQueued) return FinishOutcome.AlreadyHandled;
            MarkJobHandledLocked(job.Id);
            _queuedByJob.TryRemove(job.Id, out _);
            if (_activeVersions.TryGetValue(appId, out var active) && (queued.Version is null || SameVersion(active, queued.Version)))
                _activeVersions.TryRemove(appId, out _);

            if (job.State == "done" && job.ItemsFailed == 0)
            {
                if (row is { Follow: true })
                {
                    var version = queued.Version;
                    if (version is null && library.Current.App(appId) is { } app)
                    {
                        var sel = Selection(app);
                        if (sel.Count > 0) version = VersionMap(sel);
                    }
                    if (version is not null) store.SetLoaded(appId, version);
                }
                return FinishOutcome.Succeeded;
            }

            log.LogWarning("Prefill job {JobId} for Steam app {App} ended with state={State}, items_failed={Failed}; keeping unloaded for retry",
                job.Id, appId, job.State, job.ItemsFailed);
            return FinishOutcome.Failed;
        }
    }

    private static bool SameVersion(IReadOnlyDictionary<uint, ulong> a, IReadOnlyDictionary<uint, ulong> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    /// <summary>
    /// Fast: the last exact check if it is for the current version and nothing left the cache since,
    /// else an estimate from bytes per depot.
    /// </summary>
    public CacheState StateOf(AppInfo app, GameRow? row, IReadOnlyList<SelectedDepot>? sel = null)
    {
        sel ??= Selection(app);
        var version = CacheCheck.VersionOf(sel);
        var removedAt = cache.RemovedAt;
        var last = SteamStore.CheckedOf(row) is { } c && c.Version == version && c.CheckedAt > removedAt ? c : null;
        var bytes = check.DepotBytes(removedAt: removedAt);
        if (last is { Stored: { } stored })
        {
            // what came in for the game's own depots since the check: PCs and the engine load the current
            // version, so it counts, and the numbers follow a download as it happens
            var grown = sel.Where(d => !d.Shared).Sum(d => bytes.GetValueOrDefault(d.DepotId)) - stored;
            return grown <= 0 ? last : last with { Cached = Math.Min(last.Total, last.Cached + grown), Exact = false };
        }
        if (last is not null && Now - last.CheckedAt < 600) return last;
        var estimate = CacheCheck.Estimate(version, sel, bytes, Now);
        // an older exact check is still the better number while nothing changed in between
        return last is not null && last.Cached >= estimate.Cached ? last : estimate;
    }

    /// <summary>Whether every manifest of the game's current version is on disk (an exact check needs no line).</summary>
    public bool ManifestsAtHand(uint appId) =>
        library.Current.App(appId) is { } app && Selection(app) is { Count: > 0 } sel && sel.All(d => manifests.Has(d.DepotId, d.Manifest.Gid));

    private AppInfo App(uint appId) => library.Current.App(appId) ?? throw ApiException.NotFound();

    /// <summary>Exact check: downloads missing manifests (once), compares with the cache index.</summary>
    public async Task<(CacheState State, List<MissingChunk> Missing, IReadOnlyList<SelectedDepot> Selection)> CheckAsync(uint appId, CancellationToken ct)
    {
        var app = App(appId);
        var sel = Selection(app);
        var lists = new List<ManifestChunks>();
        foreach (var d in sel) lists.Add(await ManifestAsync(appId, d, ct));
        var cached = new Dictionary<uint, IReadOnlySet<string>>();
        var shared = sel.Where(d => d.Shared).Select(d => d.DepotId).ToHashSet();
        var (state, missing) = CacheCheck.Diff(CacheCheck.VersionOf(sel), lists, depot => cached.TryGetValue(depot, out var s) ? s : cached[depot] = check.CachedChunks(depot), Now, shared);
        // what the game's own depots held when counted: what comes in later shows without counting again
        state = state with { Stored = check.StoredBytes(sel.Where(d => !d.Shared).Select(d => d.DepotId)) };
        store.SetChecked(appId, state);
        return (state, missing, sel);
    }

    private Task<ManifestChunks> ManifestAsync(uint gameId, SelectedDepot d, CancellationToken ct) =>
        manifests.GetAsync(d.DepotId, d.Manifest.Gid, async inner =>
        {
            // The license belongs to the game or DLC even when another app serves the depot.
            var sessions = accounts.SessionsFor(d.DlcAppId ?? gameId);
            if (sessions.Count == 0) throw ApiException.Conflict("steam_offline");

            Exception? lastError = null;
            var ranked = cdn.Current.Hosts.Select(h => h.Host).ToList();
            foreach (var session in sessions)
            {
                var hosts = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var h in ranked)
                    if (seen.Add(h)) hosts.Add(h);
                try
                {
                    foreach (var h in await session.CdnHostsAsync(inner))
                        if (seen.Add(h.Host)) hosts.Add(h.Host);
                }
                catch (Exception e) when (e is not OperationCanceledException || !inner.IsCancellationRequested)
                {
                    lastError = e;
                    log.LogDebug(e, "Failed listing CDN hosts for manifest {Manifest} of depot {Depot}", d.Manifest.Gid, d.DepotId);
                    continue;
                }
                if (hosts.Count == 0) hosts.Add("");

                foreach (var host in hosts.Take(4))
                {
                    inner.ThrowIfCancellationRequested();
                    log.LogInformation("Fetching manifest {Manifest} of depot {Depot} via {Host}", d.Manifest.Gid, d.DepotId, host);
                    try
                    {
                        return await session.ManifestAsync(d.AppId, d.DepotId, d.Manifest.Gid, d.Branch, host, inner);
                    }
                    catch (Exception e) when (e is not (OperationCanceledException or ApiException) || (e is OperationCanceledException && !inner.IsCancellationRequested))
                    {
                        lastError = e;
                        log.LogDebug(e, "Manifest {Manifest} of depot {Depot} (app {App}) failed on {Host}", d.Manifest.Gid, d.DepotId, d.AppId, host);
                    }
                }
            }

            if (lastError is not null)
                log.LogWarning(lastError, "Manifest {Manifest} of depot {Depot} (app {App}) could not be fetched for game {Game} on branch {Branch}",
                    d.Manifest.Gid, d.DepotId, d.AppId, gameId, d.Branch);
            throw ApiException.Conflict("steam_manifest");
        }, ct);

    public async Task<LoadPreview> PreviewAsync(uint appId, CancellationToken ct)
    {
        var app = App(appId);
        try
        {
            var (state, missing, _) = await CheckAsync(appId, ct);
            var bytes = missing.Sum(m => (long)m.Chunk.Compressed);
            return new LoadPreview(bytes, state.Total, state.Cached, missing.Count, Finish(bytes), cache.LimitBytes - cache.UsedBytes - bytes, true);
        }
        catch (ApiException e) when (e.Code == "steam_offline")
        {
            // no connection for the manifests: the numbers from PICS are still a good guess
            var est = StateOf(app, store.Game(appId));
            return new LoadPreview(est.Missing, est.Total, est.Cached, 0, Finish(est.Missing), cache.LimitBytes - cache.UsedBytes - est.Missing, false);
        }
    }

    private long? Finish(long bytes) => bytes <= 0 ? Now : queue.EstimateFinish(bytes)?.ToUnixTimeSeconds();

    /// <summary>Queues what is missing of the current version. Returns the job id, or null if everything is cached.</summary>
    public async Task<long?> LoadAsync(uint appId, PrefillReason reason, long? requestedBy, CancellationToken ct)
    {
        var app = App(appId);
        var (state, missing, sel) = await CheckAsync(appId, ct);
        var version = VersionMap(sel);
        if (missing.Count == 0)
        {
            _activeVersions.TryRemove(appId, out _);
            store.SetLoaded(appId, version);
            return null;
        }
        var host = cdn.Best ?? ((accounts.SessionFor(appId) ?? accounts.SessionFor()) is { } s ? (await s.CdnHostsAsync(ct)).FirstOrDefault(CdnRanking.IsHttpCompatible)?.Host : null)
            ?? throw ApiException.Conflict("steam_offline");
        var lastPlayed = store.LastPlayed().TryGetValue(appId, out var lp) ? DateTimeOffset.FromUnixTimeSeconds(lp) : (DateTimeOffset?)null;
        var job = BuildJob(app, reason, Rules.Priority(reason, lastPlayed, time.GetUtcNow()), requestedBy, host, missing);
        long id;
        try
        {
            id = await queue.EnqueueAsync(job, ct);
        }
        catch (NotSupportedException)
        {
            throw ApiException.Conflict("steam_no_engine");
        }
        // Only clear pending and record the job; Loaded is updated once JobFinished confirms success with 0 failures.
        lock (_finishLock)
        {
            if (!_handledJobs.Contains(id))
            {
                _activeVersions[appId] = version;
                _queuedByJob[id] = (appId, version);
            }
            store.SetPending(appId, null);
            store.SetJob(appId, id);
        }
        log.LogInformation("Queued {Name}: {Chunks} chunks, {Gb:F2} GB ({Reason})", app.Name, missing.Count, job.Items.Sum(i => i.Size) / 1e9, reason);
        return id;
    }

    public static PrefillJob BuildJob(AppInfo app, PrefillReason reason, int priority, long? requestedBy, string host, IEnumerable<MissingChunk> missing) => new(
        "steam",
        "steam",
        app.AppId.ToString(),
        app.Name,
        reason,
        priority,
        requestedBy,
        Headers,
        missing.Select(m => new PrefillItem(host, m.Path, m.Chunk.Compressed)).ToList());
}
