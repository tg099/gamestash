using System.Collections.Concurrent;
using Dapper;
using Gamestash.Data;
using Gamestash.Prefill;
using Gamestash.Web;

namespace Gamestash.Steam;

/// <summary>
/// The background work: new versions via PICS changes (every minute), the per-game update rules,
/// purchases, preloads, games PCs loaded that nobody follows yet, play times and the CDN speed test.
/// </summary>
public sealed class SteamWatcher : BackgroundService
{
    private readonly SteamStore _store;
    private readonly SteamLibrary _library;
    private readonly SteamAccounts _accounts;
    private readonly LibrarySync _sync;
    private readonly GameLoader _loader;
    private readonly CdnRanking _cdn;
    private readonly Db _db;
    private readonly TimeProvider _time;
    private readonly ILogger<SteamWatcher> _log;
    private readonly PrefillStore? _jobs;
    private readonly Lock _finishLock = new();
    private readonly SemaphoreSlim _reconcile = new(1, 1);
    private readonly SemaphoreSlim _sweeper = new(1, 1);
    private readonly ConcurrentDictionary<uint, (int Failures, DateTimeOffset RetryAt)> _retryState = new();
    private int _sweepWanted;
    private long _freshAtTicks;
    private CancellationToken _stopping = CancellationToken.None;
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue, _lastPlayed = DateTimeOffset.MinValue;

    public SteamWatcher(SteamStore store, SteamLibrary library, SteamAccounts accounts, LibrarySync sync, GameLoader loader, CdnRanking cdn, Db db,
        IPrefillQueue queue, TimeProvider time, ILogger<SteamWatcher> log, PrefillStore? jobs = null)
    {
        _store = store;
        _library = library;
        _accounts = accounts;
        _sync = sync;
        _loader = loader;
        _cdn = cdn;
        _db = db;
        _time = time;
        _log = log;
        _jobs = jobs;
        accounts.SessionReady += OnSession;
        sync.Purchased += (account, apps) => _ = Task.Run(() => OnPurchasedAsync(apps, _stopping));
        // a download went through: mark loaded only on clean completion, otherwise schedule backoff retry
        queue.JobFinished += job =>
        {
            if (job.Service == "steam" && uint.TryParse(job.GameId, out var appId))
                _ = Task.Run(() => HandleJobFinishedAsync(job, appId));
        };
    }

    internal Task HandleJobFinishedAsync(FinishedJob job, uint appId) =>
        ApplyJobFinished(job, appId, requireQueued: false) ? RecountAsync(appId) : Task.CompletedTask;

    private bool ApplyJobFinished(FinishedJob job, uint appId, bool requireQueued)
    {
        lock (_finishLock)
        {
            switch (_loader.FinishJob(job, requireQueued))
            {
                case GameLoader.FinishOutcome.Succeeded:
                    _retryState.TryRemove(appId, out _);
                    return true;
                case GameLoader.FinishOutcome.Failed:
                    if (_store.Game(appId) is { Follow: true })
                    {
                        _retryState.AddOrUpdate(
                            appId,
                            _ => (1, _time.GetUtcNow() + BackoffDelay(1)),
                            (_, prev) => (prev.Failures + 1, _time.GetUtcNow() + BackoffDelay(prev.Failures + 1)));
                    }
                    // Even a partial download may have added chunks from shared depots.
                    return job.State == JobStates.Done;
                default:
                    return false;
            }
        }
    }

    private static TimeSpan BackoffDelay(int failures) =>
        TimeSpan.FromMinutes(Math.Min(30, 2 * (1 << Math.Min(failures - 1, 4))));

    private async Task RecountAsync(uint appId)
    {
        try
        {
            if (_loader.ManifestsAtHand(appId)) await _loader.CheckAsync(appId, CancellationToken.None);
        }
        catch (Exception e)
        {
            _log.LogDebug(e, "App {App} not counted again after its download", appId);
        }
    }

    private async Task OnSession(SteamAccount account, ISteamSession session)
    {
        await _sync.OnSessionAsync(account, session);
        await SweepAsync(_stopping);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), _time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var sessions = _accounts.Sessions();
            if (sessions.Count == 0) continue;

            // Isolate each step so one failure never prevents sweeping, play logs, or CDN ranking.
            ISteamSession? workingSession = null;
            foreach (var (_, s) in sessions)
            {
                try
                {
                    await ChangesAsync(s, stoppingToken);
                    workingSession = s;
                    break;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    _log.LogWarning(e, "Steam PICS change check failed on one session, trying next if available");
                }
            }

            var now = _time.GetUtcNow();
            foreach (var (appId, retry) in _retryState)
            {
                if (now < retry.RetryAt) continue;
                try
                {
                    await ReconcileAsync(appId, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    _log.LogWarning(e, "Retry reconcile failed for Steam app {App}", appId);
                }
            }

            if (now - _lastSweep > TimeSpan.FromMinutes(10))
            {
                try
                {
                    await SweepAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    _log.LogWarning(e, "Steam sweep failed");
                }
            }

            if (now - _lastPlayed > TimeSpan.FromHours(6))
            {
                _lastPlayed = now;
                foreach (var (a, s) in sessions)
                {
                    try
                    {
                        await _sync.PlayedAsync(a, s, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        _log.LogWarning(e, "Steam played sync failed for {Account}", a.AccountName);
                    }
                }
            }

            if (_cdn.Due)
            {
                var candidates = workingSession is not null
                    ? sessions.Select(x => x.Session).Prepend(workingSession).Distinct().ToList()
                    : sessions.Select(x => x.Session).ToList();
                foreach (var s in candidates)
                {
                    try
                    {
                        await _cdn.MeasureAsync(s, stoppingToken);
                        break;
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        _log.LogWarning(e, "Steam CDN measurement failed on session, trying next if available");
                    }
                }
            }
        }
    }

    /// <summary>
    /// When the product info was last known to be current: every change Steam reported up to then has been
    /// fetched. Tidying up relies on it (what is "old" depends on knowing the current versions).
    /// </summary>
    public DateTimeOffset? FreshAt
    {
        get => Interlocked.Read(ref _freshAtTicks) is > 0 and var t ? new DateTimeOffset(t, TimeSpan.Zero) : null;
        private set => Interlocked.Exchange(ref _freshAtTicks, value?.UtcTicks ?? 0);
    }

    /// <summary>PICS: which apps and packages changed since the last change number; refetch the ones we know.</summary>
    internal async Task ChangesAsync(ISteamSession session, CancellationToken ct)
    {
        var since = _store.ChangeNumber();
        var changes = await session.ChangesSinceAsync(since, ct);
        if (since == 0 || changes.FullUpdateNeeded)
        {
            if (since != 0)
            {
                // too far behind for a list of changes (Gamestash was off for long): every known package and app again,
                // the sweep then sees the new versions
                var allPackages = _store.PackageChangeNumbers().Keys.ToList();
                if (allPackages.Count > 0) await RefreshPackagesAsync(session, allPackages, ct);
                _log.LogInformation("Steam: too many changes missed, fetching all {Count} apps again", _library.Current.Apps.Count);
                await RefreshAppsMultiSessionAsync(session, _library.Current.Apps.Keys.ToList(), ct);
                _library.Rebuild();
                _lastSweep = DateTimeOffset.MinValue;
            }
            _store.SetChangeNumber(changes.Current);
            FreshAt = _time.GetUtcNow();
            return;
        }
        if (changes.Current == since)
        {
            FreshAt = _time.GetUtcNow();
            return;
        }

        var packageApps = new HashSet<uint>();
        var knownPackages = _store.PackageChangeNumbers();
        var licensedIds = _store.LicenseDetails().Select(x => x.License.PackageId).ToHashSet();
        var relevantPackages = changes.Packages.Where(p => knownPackages.ContainsKey(p) || licensedIds.Contains(p)).Distinct().ToList();
        if (relevantPackages.Count > 0)
        {
            _log.LogInformation("Steam: {Count} known packages changed", relevantPackages.Count);
            foreach (var appId in await RefreshPackagesAsync(session, relevantPackages, ct))
                packageApps.Add(appId);
        }

        var known = _library.Current.Apps;
        var relevant = changes.Apps.Where(known.ContainsKey).Distinct().ToList();
        if (relevant.Count > 0)
        {
            _log.LogInformation("Steam: {Count} known apps changed", relevant.Count);
            await RefreshAppsMultiSessionAsync(session, relevant, ct);
        }

        if (relevantPackages.Count > 0 || relevant.Count > 0)
        {
            _library.Rebuild();
            // a changed redistributable, DLC, or package concerns the followed games that use it
            var games = _store.Games().Where(g => g.Follow).Select(g => (uint)g.AppId)
                .Where(id => relevant.Contains(id)
                    || packageApps.Contains(id)
                    || (_library.Current.App(id) is { } app && Touches(app, relevant, packageApps)))
                .ToList();
            foreach (var id in games) await ReconcileAsync(id, ct);
        }

        _store.SetChangeNumber(changes.Current);
        FreshAt = _time.GetUtcNow();
    }

    private async Task RefreshAppsMultiSessionAsync(ISteamSession primary, IReadOnlyList<uint> appIds, CancellationToken ct)
    {
        var remaining = new HashSet<uint>(appIds);
        var sessions = _accounts.Sessions().Select(x => x.Session).ToList();
        if (sessions.Count == 0) sessions = [primary];

        // First query each app using a connected owner session if one exists, else the primary session.
        var bySession = new Dictionary<ISteamSession, List<uint>>();
        foreach (var id in remaining)
        {
            var owner = _accounts.SessionFor(id) ?? primary;
            if (!bySession.TryGetValue(owner, out var list)) bySession[owner] = list = [];
            list.Add(id);
        }

        foreach (var (s, ids) in bySession)
        {
            var got = await _sync.RefreshAppsAsync(s, ids, onlyChanged: false, ct);
            foreach (var a in got) remaining.Remove(a.AppId);
        }

        // For any app still missing (e.g. MissingToken on primary), try every remaining connected session.
        if (remaining.Count > 0)
        {
            foreach (var s in sessions)
            {
                if (remaining.Count == 0) break;
                if (bySession.ContainsKey(s)) continue;
                var got = await _sync.RefreshAppsAsync(s, remaining.ToList(), onlyChanged: false, ct);
                foreach (var a in got) remaining.Remove(a.AppId);
            }
        }
    }

    private async Task<HashSet<uint>> RefreshPackagesAsync(ISteamSession fallbackSession, IReadOnlyList<uint> packageIds, CancellationToken ct)
    {
        var licenseByPkg = _store.LicenseDetails()
            .GroupBy(x => x.License.PackageId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var sessionsByAcc = _accounts.Sessions().ToDictionary(x => x.Account.Id, x => x.Session);

        var bySession = new Dictionary<ISteamSession, List<LicenseInfo>>();
        foreach (var pkgId in packageIds)
        {
            ISteamSession target = fallbackSession;
            LicenseInfo lic = new(pkgId, 0, 0, DateTimeOffset.MinValue);
            if (licenseByPkg.TryGetValue(pkgId, out var owners))
            {
                var online = owners.FirstOrDefault(o => sessionsByAcc.ContainsKey(o.AccountId));
                if (online.License is not null)
                {
                    target = sessionsByAcc[online.AccountId];
                    lic = online.License;
                }
                else
                {
                    lic = owners[0].License;
                }
            }
            if (!bySession.TryGetValue(target, out var list)) bySession[target] = list = [];
            list.Add(lic);
        }

        var updated = new List<PackageInfo>();
        foreach (var (s, batch) in bySession)
            foreach (var chunk in batch.Chunk(200))
                foreach (var p in await s.PackageInfoAsync(chunk, ct))
                    updated.Add(Pics.ParsePackage(p.Id, p.ChangeNumber, p.Data));

        if (updated.Count == 0) return [];
        _store.SavePackages(updated);

        var appIds = updated.SelectMany(p => p.AppIds).ToHashSet();
        if (appIds.Count > 0)
        {
            var knownApps = _store.AppChangeNumbers();
            var newApps = appIds.Where(id => !knownApps.ContainsKey(id)).ToList();
            if (newApps.Count > 0)
                await _sync.RefreshAppsAsync(fallbackSession, newApps, onlyChanged: true, ct);
        }
        return appIds;
    }

    private static bool Touches(AppInfo app, IReadOnlyList<uint> changed, IReadOnlySet<uint> packageApps) =>
        app.Depots.Any(d =>
            (d.FromApp is { } f && (changed.Contains(f) || packageApps.Contains(f)))
            || (d.DlcAppId is { } dlc && (changed.Contains(dlc) || packageApps.Contains(dlc))))
        || app.Dlcs.Any(dlc => changed.Contains(dlc) || packageApps.Contains(dlc));

    /// <summary>
    /// The defaults changed: every followed game against the rules again, in the background. That fetches
    /// manifests and can take minutes on a slow line, far too long for the request that saved the settings.
    /// Asked for while one runs, it goes round once more afterwards.
    /// </summary>
    public void SweepSoon()
    {
        if (_stopping.IsCancellationRequested) return;
        Interlocked.Exchange(ref _sweepWanted, 1);
        if (!_sweeper.Wait(0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!_stopping.IsCancellationRequested && Interlocked.Exchange(ref _sweepWanted, 0) == 1)
                    await SweepAsync(_stopping);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "Steam sweep after a settings change failed");
            }
            finally
            {
                _sweeper.Release();
            }
            if (!_stopping.IsCancellationRequested && Volatile.Read(ref _sweepWanted) == 1) SweepSoon();
        });
    }

    /// <summary>All followed games against the rules, then the cache traffic for suggestions.</summary>
    internal async Task SweepAsync(CancellationToken ct)
    {
        _lastSweep = _time.GetUtcNow();
        foreach (var g in _store.Games().Where(g => g.Follow))
            await ReconcileAsync((uint)g.AppId, ct);
        if (_store.Defaults().SuggestFromCache) Suggest();
    }

    /// <summary>
    /// Brings one followed game in line with its rule: a version that differs from what was last loaded
    /// is loaded, offered, or left alone.
    /// </summary>
    public async Task ReconcileAsync(uint appId, CancellationToken ct)
    {
        await _reconcile.WaitAsync(ct);
        try
        {
            var row = _store.Game(appId);
            if (row is not { Follow: true } || _library.Current.App(appId) is not { } app) return;
            var lastJob = row.LastJob is { } lj ? _jobs?.Get(lj) : null;
            if (lastJob is { State: JobStates.Done or JobStates.Failed })
            {
                // PrefillEngine persists State = Done/Failed in SQLite before Task.Run(HandleJobFinishedAsync) completes.
                // Apply the finished-job outcome idempotently here so ReconcileAsync never treats a completed install
                // as unloaded and re-queues PrefillReason.Install instead of Update.
                var finished = new FinishedJob(lastJob.Id, lastJob.Service, lastJob.GameId, lastJob.State, lastJob.Reason, (int)lastJob.ItemsFailed);
                if (ApplyJobFinished(finished, appId, requireQueued: true)) await RecountAsync(appId);
                row = _store.Game(appId);
                if (row is not { Follow: true }) return;
            }
            var settings = _loader.SettingsOf(appId);
            var sel = _loader.Selection(app, settings);
            if (sel.Count == 0) return;
            var version = GameLoader.VersionMap(sel);
            var loaded = SteamStore.LoadedOf(row);
            if (loaded is not null && Same(loaded, version)
                && !(settings.UpdateMode == UpdateModes.Auto && lastJob is not null && _loader.NeedsRepair(row, lastJob, sel)))
            {
                _retryState.TryRemove(appId, out _);
                return;
            }
            if (_loader.IsVersionActive(appId, version)) return;
            if (_retryState.TryGetValue(appId, out var retry) && _time.GetUtcNow() < retry.RetryAt) return;

            var defaults = _store.Defaults();
            var isInitialInstall = loaded is null && !_loader.HasQueuedPriorVersion(appId);
            var reason = isInitialInstall ? PrefillReason.Install : app.Preloadable ? PrefillReason.Preload : PrefillReason.Update;
            if (reason == PrefillReason.Preload && !defaults.Preload) return;
            var lastPlayed = _store.LastPlayed().TryGetValue(appId, out var lp) ? DateTimeOffset.FromUnixTimeSeconds(lp) : (DateTimeOffset?)null;
            // following a game means loading it once; the rule decides about its updates
            var action = reason == PrefillReason.Install ? UpdateAction.Load : Rules.Decide(settings, true, lastPlayed, _time.GetUtcNow());
            switch (action)
            {
                case UpdateAction.Load:
                    await _loader.LoadAsync(appId, reason, null, ct);
                    break;
                case UpdateAction.Ask:
                    if (SteamStore.PendingOf(row) is { } p && Same(p.Manifests, version)) return;
                    var (state, missing, _) = await _loader.CheckAsync(appId, ct);
                    if (missing.Count == 0)
                    {
                        _store.SetLoaded(appId, version);
                        return;
                    }
                    _store.SetPending(appId, new PendingUpdate(version, missing.Sum(m => (long)m.Chunk.Compressed), _time.GetUtcNow().ToUnixTimeSeconds(), reason.ToString().ToLowerInvariant()));
                    _log.LogInformation("Update of {Name} waits for a decision ({Mb:F0} MB)", app.Name, state.Missing / 1e6);
                    break;
            }
        }
        catch (ApiException e) when (e.Code is "steam_offline" or "steam_no_engine")
        {
            _log.LogInformation("Update of app {App} postponed: {Code}", appId, e.Code);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // one game Steam won't hand out (a manifest refused, a depot gone) must not hold up the others
            _log.LogWarning(e, "Update of app {App} failed", appId);
        }
        finally
        {
            _reconcile.Release();
        }
    }

    internal static bool Same(IReadOnlyDictionary<uint, ulong> a, IReadOnlyDictionary<uint, ulong> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    /// <summary>"gekauft heißt laden": a new game is loaded right away, or marked as new.</summary>
    internal async Task OnPurchasedAsync(IReadOnlyList<uint> apps, CancellationToken ct)
    {
        var defaults = _store.Defaults();
        foreach (var id in apps)
        {
            if (_library.Current.App(id) is not { IsGame: true }) continue;
            // A sweep must not see the new follow until LoadAsync has recorded the purchase job.
            await _reconcile.WaitAsync(ct);
            try
            {
                if (_store.Game(id) is { Follow: true }) continue;
                if (!defaults.LoadPurchases)
                {
                    _store.SetMark(id, "new");
                    continue;
                }
                _store.SetFollow(id, true);
                await _loader.LoadAsync(id, PrefillReason.Purchase, null, ct);
            }
            catch (ApiException e)
            {
                _log.LogInformation("Purchased app {App} not queued yet: {Code}", id, e.Code);
            }
            finally
            {
                _reconcile.Release();
            }
        }
    }

    /// <summary>
    /// "automatisch aufnehmen": a PC loaded (part of) a game nobody follows – ask whether to keep it
    /// updated from now on. Only new cache entries are looked at, by their id.
    /// </summary>
    internal void Suggest()
    {
        var seen = _store.SeenObjectId();
        List<string> groups;
        long max;
        using (var c = _db.Open())
        {
            max = c.ExecuteScalar<long?>("SELECT MAX(id) FROM cache_objects") ?? 0;
            // the cache was emptied: ids start again from the bottom, so everything there is new
            if (max < seen) seen = 0;
            if (max <= seen) return;
            groups = c.Query<string>("SELECT DISTINCT grp FROM cache_objects WHERE service = 'steam' AND id > @seen", new { seen }).AsList();
        }
        var snap = _library.Current;
        var rows = _store.Games().ToDictionary(g => (uint)g.AppId);
        foreach (var grp in groups)
        {
            if (!uint.TryParse(grp, out var depot) || !snap.DepotGame.TryGetValue(depot, out var game)) continue;
            if (snap.App(game) is not { IsGame: true } || !snap.Owners.ContainsKey(game)) continue;
            if (rows.TryGetValue(game, out var row) && (row.Follow || row.Mark != "")) continue;
            _store.SetMark(game, "suggested");
            rows[game] = new GameRow { AppId = game, Mark = "suggested" };
        }
        _store.SetSeenObjectId(max);
    }
}
