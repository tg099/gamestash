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

    public PlatformWatcher(PlatformLoader loader, PlatformStore store, PrefillStore jobs, IPrefillQueue queue, TimeProvider time, ILogger<PlatformWatcher> log)
    {
        this.loader = loader;
        this.store = store;
        this.jobs = jobs;
        this.time = time;
        this.log = log;
        // a download went through: the game's numbers are counted again at once
        queue.JobFinished += job =>
        {
            if (loader.All.Any(p => p.Service == job.Service)) _ = Task.Run(() => RecountAsync(job.Service, job.GameId));
        };
    }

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
    private readonly ConcurrentDictionary<string, PlatformStatus> _status = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _due = new();
    private readonly ConcurrentDictionary<(string, string), int> _stages = new();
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
            if (string.IsNullOrEmpty(row.Version) || row.Version == row.Loaded) continue;
            if (PlatformStore.PendingOf(row) is { } pending && pending.Version == row.Version) continue;
            await ApplyRuleAsync(row, ct);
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

    /// <summary>Games whose index files were loaded first: once that job is through, plan again and load the rest.</summary>
    private async Task StagesAsync(string service, CancellationToken ct)
    {
        foreach (var row in store.Games(service).Where(g => g.StageJob is not null))
        {
            var job = jobs.Get(row.StageJob!.Value);
            if (job is not null && job.State is "waiting" or "running" or "paused") continue;
            var key = (service, row.GameId);
            var round = _stages.AddOrUpdate(key, 1, (_, n) => n + 1);
            if (job is null || job.State == "cancelled" || round > 3)
            {
                // cancelled by someone, or the index files keep failing: stop here
                store.SetStage(service, row.GameId, null);
                _stages.TryRemove(key, out _);
                continue;
            }
            try
            {
                var (_, staged) = await loader.LoadAsync(service, row.GameId, job.Reason == "update" ? PrefillReason.Update : PrefillReason.Manual, job.RequestedBy, ct);
                if (!staged) _stages.TryRemove(key, out _);
            }
            catch (ApiException e)
            {
                log.LogInformation("{Service} {Game}: continuing after the index files failed: {Code}", service, row.GameId, e.Code);
            }
        }
    }
}
