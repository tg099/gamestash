using System.Collections.Concurrent;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Steam;
using Gamestash.Web;

namespace Gamestash.Platforms;

/// <summary>How a platform's last look went.</summary>
public sealed record PlatformStatus(long? SyncedAt, string? Error);

/// <summary>
/// Every few minutes per platform: the current list of games and versions, then the update rules for
/// followed games (load, ask or leave). Once a minute: plans that waited for index files continue.
/// </summary>
public sealed class PlatformWatcher : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(30);
    /// <summary>A followed game whose files grew (a PC loads it) is counted again at most this often.</summary>
    private static readonly TimeSpan RecountEvery = TimeSpan.FromMinutes(2);
    private readonly PlatformLoader loader;
    private readonly PlatformStore store;
    private readonly PrefillStore jobs;
    private readonly TimeProvider time;
    private readonly ILogger<PlatformWatcher> log;
    private readonly ConcurrentDictionary<(string, string), (long Bytes, DateTimeOffset At)> _counted = new();
    private readonly Lock _finishLock = new();
    private readonly HashSet<long> _handledJobs = [];
    private readonly Queue<long> _handledJobOrder = [];

    private void MarkJobHandledLocked(long jobId)
    {
        if (!_handledJobs.Add(jobId)) return;
        _handledJobOrder.Enqueue(jobId);
        while (_handledJobOrder.Count > 1024)
            _handledJobs.Remove(_handledJobOrder.Dequeue());
    }

    public PlatformWatcher(PlatformLoader loader, PlatformStore store, PrefillStore jobs, IPrefillQueue queue, TimeProvider time, ILogger<PlatformWatcher> log)
    {
        this.loader = loader;
        this.store = store;
        this.jobs = jobs;
        this.time = time;
        this.log = log;
        // a download went through: update loaded state / retry backoff, and recount the game's numbers
        queue.JobFinished += OnJobFinished;
    }

    private void OnJobFinished(FinishedJob job)
    {
        if (!loader.All.Any(p => p.Service == job.Service)) return;
        HandleJobFinished(job);
        _ = Task.Run(() => RecountAsync(job.Service, job.GameId));
    }

    internal void HandleJobFinished(FinishedJob job)
    {
        lock (_finishLock)
            HandleJobFinishedLocked(job, requireKnownVersion: false);
    }

    private void HandleJobFinishedLocked(FinishedJob job, bool requireKnownVersion)
    {
        if (_handledJobs.Contains(job.Id)) return;
        var row = store.Game(job.Service, job.GameId);
        if (row is null) return;
        if (row.StageJob == job.Id || loader.IsStaging(job.Service, job.GameId)) return;
        if (row.LastJob is { } last && last != job.Id) return;
        if (requireKnownVersion && string.IsNullOrEmpty(loader.JobVersion(job.Id))) return;
        MarkJobHandledLocked(job.Id);
        var version = loader.TakeJobVersion(job.Id);
        var key = (job.Service, job.GameId);
        if (job.State == JobStates.Done && job.ItemsFailed == 0)
        {
            var loadedVersion = !string.IsNullOrEmpty(version) ? version : row.Version;
            if (!string.IsNullOrEmpty(loadedVersion)) store.SetLoaded(job.Service, job.GameId, loadedVersion);
            _retries.TryRemove(key, out _);
            _retryCounts.TryRemove(key, out _);
            return;
        }
        if (row.Follow && !row.Gone && row.StageJob is null)
            ScheduleRetry(job.Service, job.GameId, row.Version ?? "", ParseReason(job.Reason));
    }

    private PlatformGameRow? ReconcileFinishedLastJob(PlatformGameRow row)
    {
        if (row.LastJob is not { } lj || jobs.Get(lj) is not { } lastJob) return row;
        if (lastJob.State is not (JobStates.Done or JobStates.Failed)) return row;
        lock (_finishLock)
        {
            HandleJobFinishedLocked(
                new FinishedJob(lastJob.Id, lastJob.Service, lastJob.GameId, lastJob.State, lastJob.Reason, (int)lastJob.ItemsFailed),
                requireKnownVersion: true);
        }
        return store.Game(row.Service, row.GameId);
    }

    private void ScheduleRetry(string service, string gameId, string version, PrefillReason reason)
    {
        var key = (service, gameId);
        var attempt = _retryCounts.AddOrUpdate(key, (version, 1), (_, prev) =>
            prev.Version == version ? (version, prev.Attempts + 1) : (version, 1)).Attempts;
        if (attempt > MaxRetries) return;
        var delay = TimeSpan.FromMinutes(Math.Min(30, 1 << Math.Min(attempt - 1, 5)));
        _retries[key] = new RetryEntry(version, time.GetUtcNow() + delay, reason);
    }

    internal bool HasPendingRetry(string service, string gameId) => _retries.ContainsKey((service, gameId));

    private async Task RecountAsync(string service, string id)
    {
        try
        {
            if (store.Game(service, id) is not { } row) return;
            if (!loader.Recount(row)) await loader.CheckAsync(service, id, CancellationToken.None);
            _counted[(service, id)] = (loader.BytesOf(row), time.GetUtcNow());
        }
        catch (Exception e)
        {
            log.LogDebug(e, "{Service} {Game} not counted again after its download", service, id);
        }
    }

    /// <summary>Followed games whose files grew since they were counted (a PC is loading them): counted again.</summary>
    private void RecountGrown(string service)
    {
        var now = time.GetUtcNow();
        foreach (var row in store.Games(service).Where(g => g.Follow && !g.Gone))
        {
            var bytes = loader.BytesOf(row);
            var key = (service, row.GameId);
            if (!_counted.TryGetValue(key, out var last))
            {
                _counted[key] = (bytes, now);
                continue;
            }
            if (bytes == last.Bytes || now - last.At < RecountEvery) continue;
            if (loader.Recount(row)) _counted[key] = (bytes, now);
        }
    }
    private const int MaxRetries = 5;
    private sealed record RetryEntry(string Version, DateTimeOffset RetryAt, PrefillReason Reason);
    private readonly ConcurrentDictionary<string, PlatformStatus> _status = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _due = new();
    private readonly ConcurrentDictionary<(string, string), int> _stages = new();
    private readonly ConcurrentDictionary<(string, string), RetryEntry> _retries = new();
    private readonly ConcurrentDictionary<(string, string), (string Version, int Attempts)> _retryCounts = new();
    private readonly SemaphoreSlim _round = new(1, 1);

    public PlatformStatus StatusOf(string service) => _status.GetValueOrDefault(service) ?? new PlatformStatus(null, null);

    /// <summary>Look again soon (an account was linked, a product added, a setting changed).</summary>
    public void Poke(string service) => _due[service] = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // a moment after the start: the cache and the other features first
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), time, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), time);
        do
        {
            try
            {
                await RoundAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Platform watch round failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RoundAsync(CancellationToken ct)
    {
        await _round.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow();
            foreach (var p in loader.All)
            {
                // each platform on its own: one that answers oddly doesn't hold up the others
                try
                {
                    if (now >= _due.GetValueOrDefault(p.Service))
                    {
                        _due[p.Service] = now + Every;
                        await SyncAsync(p, ct);
                    }
                    await StagesAsync(p.Service, ct);
                    await RetryFailedAsync(p.Service, now, ct);
                    RecountGrown(p.Service);
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    log.LogWarning(e, "{Service}: watch round failed", p.Service);
                    _status[p.Service] = StatusOf(p.Service) with { Error = e is ApiException a ? a.Code : "unreachable" };
                }
            }
        }
        finally
        {
            _round.Release();
        }
    }

    /// <summary>The platform's list now, then the update rules.</summary>
    public async Task SyncAsync(IGamePlatform p, CancellationToken ct)
    {
        IReadOnlyList<PlatformTitle> titles;
        try
        {
            titles = await p.TitlesAsync(ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidDataException or System.Text.Json.JsonException or ApiException or UpstreamException && !ct.IsCancellationRequested)
        {
            log.LogInformation("{Service}: list of games not refreshed: {Message}", p.Service, e.Message);
            _status[p.Service] = StatusOf(p.Service) with { Error = e is ApiException a ? a.Code : "unreachable" };
            return;
        }
        var first = store.Games(p.Service).Count == 0;
        store.Sync(p.Service, titles, first);
        _status[p.Service] = new PlatformStatus(time.GetUtcNow().ToUnixTimeSeconds(), null);

        foreach (var row in store.Games(p.Service).Where(g => g.Follow && !g.Gone && g.StageJob is null))
        {
            var current = ReconcileFinishedLastJob(row);
            if (current is null || !current.Follow || current.Gone || current.StageJob is not null) continue;
            if (string.IsNullOrEmpty(current.Version) || current.Version == current.Loaded) continue;
            if (PlatformStore.PendingOf(current) is { } pending && pending.Version == current.Version) continue;
            var key = (p.Service, current.GameId);
            if (_retries.TryGetValue(key, out var retry))
            {
                if (retry.Version == current.Version) continue;
                _retries.TryRemove(key, out _);
                _retryCounts.TryRemove(key, out _);
            }
            if (current.LastJob is { } lj && jobs.Get(lj) is { } lastJob && JobStates.Open(lastJob.State)
                && loader.JobVersion(lj) == current.Version) continue;
            await ApplyRuleAsync(current, ct);
        }
    }

    /// <summary>A followed game never loaded yet is loaded (following means: once); a new version goes by its rule.</summary>
    internal async Task ApplyRuleAsync(PlatformGameRow row, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(row.Loaded))
        {
            try
            {
                await loader.LoadAsync(row.Service, row.GameId, PrefillReason.Install, null, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogInformation("{Service} {Game}: not loaded yet: {Message}", row.Service, row.GameId, e is ApiException a ? a.Code : e.Message);
            }
            return;
        }
        await UpdateAsync(row, ct);
    }

    /// <summary>A followed game has a new version: load it, ask, or leave it, as its update mode says.</summary>
    private async Task UpdateAsync(PlatformGameRow row, CancellationToken ct)
    {
        var s = loader.SettingsOf(row.Service, row);
        var played = row.LastPlayed is { } lp ? DateTimeOffset.FromUnixTimeSeconds(lp) : (DateTimeOffset?)null;
        var action = Decide(s, played, time.GetUtcNow());
        try
        {
            switch (action)
            {
                case UpdateAction.Load:
                    await loader.LoadAsync(row.Service, row.GameId, PrefillReason.Update, null, ct);
                    break;
                case UpdateAction.Ask:
                    var (state, missing, plan) = await loader.CheckAsync(row.Service, row.GameId, ct);
                    var bytes = plan.Complete ? missing.Sum(m => m.Size) : state.Missing;
                    if (bytes <= 0 && plan.Complete) store.SetLoaded(row.Service, row.GameId, plan.Version);
                    else store.SetPending(row.Service, row.GameId, new PlatformPending(plan.Version, bytes, time.GetUtcNow().ToUnixTimeSeconds()));
                    break;
            }
        }
        catch (ApiException e)
        {
            log.LogInformation("{Service} {Game}: update not handled: {Code}", row.Service, row.GameId, e.Code);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "{Service} {Game}: update failed", row.Service, row.GameId);
        }
    }

    public static UpdateAction Decide(PlatformSettings s, DateTimeOffset? lastPlayed, DateTimeOffset now) => s.UpdateMode switch
    {
        UpdateModes.Auto => UpdateAction.Load,
        UpdateModes.Ask => UpdateAction.Ask,
        UpdateModes.Played => lastPlayed is { } t && now - t <= TimeSpan.FromDays(Math.Max(1, s.PlayedDays)) ? UpdateAction.Load : UpdateAction.Skip,
        _ => UpdateAction.Skip,
    };

    private async Task RetryFailedAsync(string service, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var (key, entry) in _retries)
        {
            if (key.Item1 != service || now < entry.RetryAt) continue;
            if (!_retries.TryRemove(KeyValuePair.Create(key, entry))) continue;
            var row = store.Game(service, key.Item2);
            if (row is null || !row.Follow || row.Gone || row.StageJob is not null) continue;
            row = ReconcileFinishedLastJob(row);
            if (row is null || !row.Follow || row.Gone || row.StageJob is not null) continue;
            if (string.IsNullOrEmpty(row.Version) || row.Version == row.Loaded) continue;
            if (row.LastJob is { } lj && jobs.Get(lj) is { } lastJob && JobStates.Open(lastJob.State)) continue;
            try
            {
                await loader.LoadAsync(service, key.Item2, entry.Reason, null, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogInformation("{Service} {Game}: retry postponed: {Message}", service, key.Item2, e is ApiException a ? a.Code : e.Message);
                ScheduleRetry(service, key.Item2, row.Version, entry.Reason);
            }
        }
    }

    private static PrefillReason ParseReason(string reason) => reason.ToLowerInvariant() switch
    {
        "update" => PrefillReason.Update,
        "install" => PrefillReason.Install,
        "preload" => PrefillReason.Preload,
        "purchase" => PrefillReason.Purchase,
        "request" => PrefillReason.Request,
        _ => PrefillReason.Manual,
    };

    /// <summary>Games whose index files were loaded first: once that job is through, plan again and load the rest.</summary>
    private async Task StagesAsync(string service, CancellationToken ct)
    {
        foreach (var row in store.Games(service).Where(g => g.StageJob is not null))
        {
            var job = jobs.Get(row.StageJob!.Value);
            if (job is not null && job.State is "waiting" or "running" or "paused") continue;
            var key = (service, row.GameId);
            var round = _stages.AddOrUpdate(key, 1, (_, n) => n + 1);
            if (job is null || job.State is JobStates.Cancelled or JobStates.Failed || round > 3)
            {
                // cancelled by someone, failed completely, or the index files keep failing: stop here
                store.SetStage(service, row.GameId, null);
                _stages.TryRemove(key, out _);
                if (job?.State == JobStates.Failed && row.Follow && !row.Gone && !string.IsNullOrEmpty(row.Version))
                    ScheduleRetry(service, row.GameId, row.Version, ParseReason(job.Reason));
                continue;
            }
            try
            {
                var (_, staged) = await loader.LoadAsync(service, row.GameId, ParseReason(job.Reason), job.RequestedBy, ct);
                if (!staged) _stages.TryRemove(key, out _);
            }
            catch (ApiException e)
            {
                log.LogInformation("{Service} {Game}: continuing after the index files failed: {Code}", service, row.GameId, e.Code);
            }
        }
    }
}
