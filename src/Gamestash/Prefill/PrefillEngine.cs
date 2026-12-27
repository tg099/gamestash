using System.Collections.Concurrent;
using Gamestash.Notify;
using Gamestash.Proxy;

namespace Gamestash.Prefill;

/// <summary>
/// Loads queued files into the cache over the internet line, gently. Every file is fetched through the
/// cache exactly like a PC would (same key, same slices, shared with PCs asking at the same moment), so
/// a later download of the game comes from the cache at LAN speed. What is there already is skipped.
///
/// Once a second the engine decides whether it may load at all (game mode, time window, PCs loading
/// from the internet right now) and how fast (the window's cap, and the latency controller that backs
/// off as soon as the line fills up). One shared token bucket enforces the rate on all prefill
/// downloads; a few connections in parallel, adapted to what the line takes, keep it full.
/// </summary>
public sealed class PrefillEngine : BackgroundService, IPrefillQueue
{
    /// <summary>The live view's "PC" for prefill sessions.</summary>
    public const string Client = "prefill";

    /// <summary>Finished jobs stay in the list this long.</summary>
    public const int FinishedKeptDays = 30;
    private const int MaxConnections = 8;
    private const int MaxAttempts = 5;
    /// <summary>While paused, slices already on their way finish at this trickle instead of stalling until the server gives up.</summary>
    internal const double PausedRate = 64 * 1024;
    /// <summary>A PC loading from the internet faster than this counts as "someone is downloading".</summary>
    private const double LiveMissSpeed = 20_000;
    private static readonly TimeSpan LiveHold = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Horizon = TimeSpan.FromDays(21);
    /// <summary>Seconds between two sorts of the queue by play habits.</summary>
    private const int SortEvery = 15 * 60;

    private readonly PrefillStore _store;
    private readonly CacheStore _cache;
    private readonly SliceFetcher _fetcher;
    private readonly Traffic _traffic;
    private readonly GameMode _gameMode;
    private readonly PrefillSettingsStore _settings;
    private readonly LatencyController _latency;
    private readonly IRttProbe _probe;
    private readonly PrefillThrottle _throttle;
    private readonly INotifier _notifier;
    private readonly QueueOrder _order;
    private readonly TimeProvider _time;
    private readonly ILogger<PrefillEngine> _log;

    private readonly Lock _lock = new();
    private readonly Dictionary<long, long> _cursor = [];
    private readonly HashSet<long> _inflight = [];
    private readonly Dictionary<long, int> _inflightPerJob = [];
    private readonly Dictionary<long, (long JobId, DateTimeOffset At)> _retryAt = [];
    private readonly Dictionary<long, DateTimeOffset> _jobRetryUntil = [];
    private readonly ConcurrentDictionary<long, long> _partial = new();
    private readonly ConcurrentDictionary<long, long> _partialFetched = new();
    private readonly ConcurrentDictionary<long, IReadOnlyList<KeyValuePair<string, string[]>>> _headers = new();
    private readonly Dictionary<string, IUrlSigner> _signers;
    private readonly Dictionary<string, ICdnHostPool> _hostPools;
    private readonly CancellationToken _appStopping;
    // signed addresses per job: asked for in batches just before they're needed, and only used for a while
    private readonly ConcurrentDictionary<long, ConcurrentDictionary<string, (SignedUrl Url, DateTimeOffset At)>> _signed = new();
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _signing = new();
    private static readonly TimeSpan SignedFor = TimeSpan.FromMinutes(15);
    private const int SignBatch = 256;
    private const int MaxResign = 3;
    private const int MaxHostFailovers = 5;
    private const double MinLearnedSpeed = 256 * 1024;
    private volatile HashSet<long> _runnable = [];
    private int _workers;
    private int _desired = 3;
    private double _speed;
    private long _lastBytes;
    private sealed class ServiceBackoff
    {
        public int Streak;
        public long OfflineUntilTicks = DateTimeOffset.MinValue.UtcTicks;
    }
    private readonly ConcurrentDictionary<string, ServiceBackoff> _serviceBackoff = new(StringComparer.Ordinal);
    private readonly Lock _evalLock = new();
    private DateTimeOffset _liveUntil = DateTimeOffset.MinValue;
    private long _storageUntilTicks = DateTimeOffset.MinValue.UtcTicks;
    private (DateTimeOffset At, List<Segment> List)? _segments;
    // the plan per kind of download and platform (windows can be limited to some), a minute at a time
    private readonly ConcurrentDictionary<(string Kind, string Service), (DateTimeOffset At, List<Segment> List)> _plans = new();
    private volatile Gate _gate = new(false, "idle", null, 0, null);
    private readonly PlayLog? _plays;
    private volatile PrefillSettingsStore.Today _today;
    private int _todaySavedAt;
    private bool _todayDirty;

    /// <param name="Open">new slices may start</param>
    /// <param name="Reason">why not (game_mode, window, daily, live, offline), or idle; null while loading</param>
    /// <param name="Until">when that ends, if known</param>
    /// <param name="Rate">bytes per second allowed now (infinity: no limit)</param>
    /// <param name="Rule">the time window's rule now</param>
    public sealed record Gate(bool Open, string? Reason, DateTimeOffset? Until, double Rate, Rule? Rule);

    public PrefillEngine(PrefillStore store, CacheStore cache, SliceFetcher fetcher, Traffic traffic, GameMode gameMode,
        PrefillSettingsStore settings, LatencyController latency, IRttProbe probe, PrefillThrottle throttle, INotifier notifier,
        QueueOrder order, TimeProvider time, ILogger<PrefillEngine> log, IEnumerable<IUrlSigner>? signers = null, PlayLog? plays = null,
        IEnumerable<ICdnHostPool>? hostPools = null, IHostApplicationLifetime? lifetime = null)
    {
        _plays = plays;
        _today = settings.LoadToday();
        _signers = (signers ?? []).ToDictionary(x => x.Service, StringComparer.Ordinal);
        _hostPools = (hostPools ?? []).ToDictionary(x => x.Service, StringComparer.Ordinal);
        _appStopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        _store = store;
        _cache = cache;
        _fetcher = fetcher;
        _traffic = traffic;
        _gameMode = gameMode;
        _settings = settings;
        _latency = latency;
        _probe = probe;
        _throttle = throttle;
        _notifier = notifier;
        _order = order;
        _time = time;
        _log = log;
        // game mode and new settings act at once, not with the next tick
        gameMode.Changed += Wake;
        settings.Changed += () =>
        {
            lock (_evalLock) _segments = null;
            _plans.Clear();
            Sort();
            Wake();
        };
    }

    public Gate Current => _gate;

    /// <summary>What prefill loaded from the internet today (local calendar day).</summary>
    public long BytesToday => _today.Day == TodayNumber() ? _today.Bytes : 0;

    private int TodayNumber() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _time.LocalTimeZone).DateTime).DayNumber;

    /// <summary>Counts what came from the internet towards today, and keeps it now and then (it survives a restart).</summary>
    private void CountToday(long bytes)
    {
        var day = TodayNumber();
        if (_today.Day != day)
        {
            _today = new PrefillSettingsStore.Today(day, 0);
            _todayDirty = true;
        }
        if (bytes > 0)
        {
            _today = _today with { Bytes = _today.Bytes + bytes };
            _todayDirty = true;
        }
        if (++_todaySavedAt >= 30)
        {
            _todaySavedAt = 0;
            if (_todayDirty)
            {
                _settings.SaveToday(_today);
                _todayDirty = false;
            }
        }
    }

    /// <summary>The next local midnight, when the daily limit starts again.</summary>
    private DateTimeOffset NextMidnight()
    {
        var zone = _time.LocalTimeZone;
        var local = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime.Date.AddDays(1);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }
    public int Connections => Volatile.Read(ref _workers);
    public double Speed => _speed;
    public LatencyController Latency => _latency;

    /// <summary>The time zone the windows are read in (TZ of the container).</summary>
    public TimeZoneInfo Zone => _time.LocalTimeZone;

    /// <summary>The zone's readable name for the UI: .NET may report an alias (Europe/Berlin as Atlantic/Jan_Mayen).</summary>
    public string ZoneName => Texts.ServerLanguage.ZoneName(_time);

    /// <summary>What a job has loaded so far, including files that are half done.</summary>
    public long Partial(long jobId) => _partial.GetValueOrDefault(jobId);

    /// <summary>What still has to come from the internet for a job, less what half-done files already got.</summary>
    public long Needed(JobRow job) => Math.Max(0, job.BytesNeeded - _partialFetched.GetValueOrDefault(job.Id));

    // ------------------------------------------------------------------ IPrefillQueue
    public async Task<long> EnqueueAsync(PrefillJob job, CancellationToken ct)
    {
        if (_store.FindOpenDuplicate(job) is { } existing) return existing;
        var id = await Task.Run(() => _store.Insert(job), ct);
        _log.LogInformation("Queued {Title}: {Count} files, {Gb:F2} GB", job.Title, job.Items.Count, job.Items.Sum(i => i.Size) / 1e9);
        // a game's new plan (other languages, a newer version) replaces what was still queued for it: the
        // old job would load files the game no longer needs. What it loaded stays in the cache and counts
        // for the new job, so the list shows one download and not a cancelled one.
        if (job.GameId.Length > 0)
            foreach (var old in _store.Supersede(id))
            {
                Forget(old);
                _log.LogInformation("Job {Old} of {Title} replaced by {New}", old, job.Title, id);
            }
        Sort();
        Wake();
        return id;
    }

    /// <summary>Sorts the queue by play habits (if that is on); a failure leaves the order as it is.</summary>
    private void Sort()
    {
        try
        {
            _order.Apply();
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            _log.LogWarning(e, "Sorting the queue failed");
        }
    }

    public event Action<FinishedJob>? JobFinished;

    public int Cancel(string? service, string? gameId)
    {
        var ids = _store.CancelOpen(service, gameId);
        foreach (var id in ids) Forget(id);
        if (ids.Count > 0)
        {
            _log.LogInformation("Stopped {Count} prefill jobs ({Service} {Game})", ids.Count, service ?? "all", gameId ?? "all");
            Wake();
        }
        return ids.Count;
    }

    /// <summary>A job that ended outside the loop (cancelled): its bookkeeping goes.</summary>
    internal void Forget(long jobId)
    {
        lock (_lock)
        {
            _cursor.Remove(jobId);
            ClearJobRetryLocked(jobId);
        }
        _partial.TryRemove(jobId, out _);
        _partialFetched.TryRemove(jobId, out _);
        _headers.TryRemove(jobId, out _);
        _signed.TryRemove(jobId, out _);
        _signing.TryRemove(jobId, out _);
    }

    private void ClearJobRetryLocked(long jobId)
    {
        _jobRetryUntil.Remove(jobId);
        List<long>? stale = null;
        foreach (var (itemId, entry) in _retryAt)
            if (entry.JobId == jobId)
                (stale ??= []).Add(itemId);
        if (stale is not null)
            foreach (var itemId in stale) _retryAt.Remove(itemId);
    }

    public DateTimeOffset? EstimateFinish(long bytes) => EstimateFinish(bytes, _time.GetUtcNow());

    private DateTimeOffset? EstimateFinish(long bytes, DateTimeOffset now)
    {
        if (bytes <= 0) return now;
        var line = LineSpeed();
        var latency = _settings.Current.LatencyControl;
        return WeekSchedule.Finish(bytes, Segments(now), r => RateOf(r, line, latency));
    }

    /// <summary>
    /// When each open job is done: they run one after the other in queue order, so a job's finish is when
    /// all bytes before it and its own are loaded. Paused jobs have none.
    /// </summary>
    public Dictionary<long, DateTimeOffset?> Finishes(IReadOnlyList<JobRow> open)
    {
        var now = _time.GetUtcNow();
        var result = new Dictionary<long, DateTimeOffset?>();
        long sum = 0;
        foreach (var j in open)
        {
            if (j.State == JobStates.Paused)
            {
                result[j.Id] = null;
                continue;
            }
            sum += Needed(j);
            result[j.Id] = EstimateFinish(sum, now);
        }
        return result;
    }

    /// <summary>
    /// How fast prefill loads during a stretch with this rule. With latency control it leaves a share of the
    /// line free; with a cap it never goes faster than that. Unknown line: unknown, unless capped.
    /// </summary>
    internal static double? RateOf(Rule rule, double line, bool latency)
    {
        if (rule.Mode == Modes.Off) return 0;
        var usable = line > 0 ? line * (latency ? 0.85 : 0.95) : (double?)null;
        return rule.CapBytesPerSecond is { } cap ? Math.Min(cap, usable ?? cap) : usable;
    }

    /// <summary>The line's speed as learned from downloads, else what prefill itself managed (ignoring decayed idle noise).</summary>
    private double LineSpeed() => _traffic.LineBytesPerSecond > 0 ? _traffic.LineBytesPerSecond : (_speed >= MinLearnedSpeed ? _speed : 0);

    private List<Segment> Segments(DateTimeOffset now)
    {
        lock (_evalLock)
        {
            var cached = _segments;
            if (cached is { } c && now - c.At < TimeSpan.FromMinutes(1) && now >= c.At) return Trim(c.List, now);
            var list = WeekSchedule.Of(_settings.Current).Segments(now, Horizon, _time.LocalTimeZone);
            _segments = (now, list);
            return list;
        }
    }

    /// <summary>The plan for one kind of download on one platform: the windows that apply to it.</summary>
    private List<Segment> SegmentsFor(string kind, string service, DateTimeOffset now)
    {
        var s = _settings.Current;
        // no window limited to anything: the same plan for every download
        if (s.Windows.All(w => w.Kinds is null && w.Services is null)) return Segments(now);
        if (_plans.TryGetValue((kind, service), out var c) && now - c.At < TimeSpan.FromMinutes(1) && now >= c.At) return Trim(c.List, now);
        var list = WeekSchedule.Of(s, kind, service).Segments(now, Horizon, _time.LocalTimeZone);
        _plans[(kind, service)] = (now, list);
        return list;
    }

    /// <summary>
    /// What applies to one download now: full speed if it has priority, else its time window, or off
    /// once the daily limit is reached; with why and until when it is off.
    /// </summary>
    private (Rule Rule, string? Why, DateTimeOffset? Until) RuleOf(JobRow job, DateTimeOffset now, PrefillSettings s, IReadOnlySet<(string, string)> played)
    {
        if (s.Rules.Skips(job.Reason, () => played.Contains((job.Service, job.GameId)))) return (Rule.Full, null, null);
        var segments = SegmentsFor(Kinds.Of(job.Reason), job.Service, now);
        var rule = segments[0].Rule;
        if (rule.Mode == Modes.Off) return (rule, "window", WeekSchedule.NextOpen(segments));
        if (s.DailyGb is { } gb && BytesToday >= gb * 1e9) return (Rule.Off, "daily", NextMidnight());
        return (rule, null, segments[0].End);
    }

    private static List<Segment> Trim(List<Segment> list, DateTimeOffset now)
    {
        var i = list.FindIndex(s => s.End > now);
        if (i < 0) return list;
        var rest = list.GetRange(i, list.Count - i);
        rest[0] = rest[0] with { Start = now };
        return rest;
    }

    // ------------------------------------------------------------------ the loop
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _store.ResetRunning();
        Sort();
        _lastBytes = _throttle.Bytes;
        var probing = ProbeAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _time);
        var tick = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var bytes = _throttle.Bytes;
                    var delta = bytes - _lastBytes;
                    _lastBytes = bytes;
                    _speed = _speed * 0.5 + delta * 0.5;
                    if (delta == 0 && _speed < 1024) _speed = 0;
                    CountToday(delta);
                    Evaluate(delta);
                    if (++tick % 5 == 0) Adapt();
                    // what will probably be played changes with the hour and with every game started
                    if (tick % SortEvery == 0)
                    {
                        _order.Prune();
                        Sort();
                    }
                    Spawn(stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    // the next second decides again
                    _log.LogWarning(e, "Prefill step failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down: unfinished files stay queued and continue after the restart
        }
        finally
        {
            if (_todayDirty)
            {
                try { _settings.SaveToday(_today); _todayDirty = false; }
                catch (Exception e) { _log.LogWarning(e, "Saving daily prefill total failed"); }
            }
        }
        await probing;
    }

    /// <summary>Game mode switched, settings changed, a job was added or moved: decide again now.</summary>
    public void Wake()
    {
        try
        {
            Evaluate(null);
        }
        catch (Exception e)
        {
            // called from settings, game mode and the queue's endpoints: their change is saved either way,
            // the loop decides again within a second
            _log.LogWarning(e, "Prefill step failed");
        }
    }

    private long OfflineUntilTicks(string service) =>
        _serviceBackoff.TryGetValue(service, out var b) ? Interlocked.Read(ref b.OfflineUntilTicks) : DateTimeOffset.MinValue.UtcTicks;

    private DateTimeOffset OfflineUntil(string service) =>
        new(OfflineUntilTicks(service), TimeSpan.Zero);

    private void Evaluate(long? bytesLastSecond)
    {
        lock (_evalLock)
        {
            var now = _time.GetUtcNow();
            var nowTicks = now.UtcTicks;
            var s = _settings.Current;
            var open = _store.Open().Where(j => j.State != JobStates.Paused).ToList();

            // Clear backoff for services that no longer have any active (non-paused) open jobs,
            // and reset streak once an offline cooldown has elapsed so one glitch doesn't immediately re-trigger 10 min.
            var openServices = open.Select(j => j.Service).ToHashSet(StringComparer.Ordinal);
            foreach (var (svc, b) in _serviceBackoff)
            {
                if (!openServices.Contains(svc))
                {
                    _serviceBackoff.TryRemove(svc, out _);
                    continue;
                }
                var ticks = Interlocked.Read(ref b.OfflineUntilTicks);
                if (ticks > DateTimeOffset.MinValue.UtcTicks && nowTicks >= ticks
                    && Interlocked.CompareExchange(ref b.OfflineUntilTicks, DateTimeOffset.MinValue.UtcTicks, ticks) == ticks)
                {
                    Volatile.Write(ref b.Streak, 0);
                }
            }

            // Snapshot jobs whose pending items are all in future retry backoff so they don't starve other runnable jobs
            HashSet<long>? retryWaiting = null;
            lock (_lock)
            {
                List<long>? expiredJobs = null;
                foreach (var (jobId, until) in _jobRetryUntil)
                {
                    if (now < until) (retryWaiting ??= []).Add(jobId);
                    else (expiredJobs ??= []).Add(jobId);
                }
                if (expiredJobs is not null)
                    foreach (var jobId in expiredJobs) _jobRetryUntil.Remove(jobId);
            }

            // each download's own rule: windows can be limited to some downloads, some have priority. Those
            // with the most generous rule load (with priority: alone, at full speed); the others wait.
            IReadOnlySet<(string, string)> played = s.Rules.Played && _plays is { } p
                ? p.Since(p.Today - s.Rules.PlayedDays + 1).Keys.ToHashSet()
                : new HashSet<(string, string)>();
            var rules = open.Select(j => (Job: j, R: RuleOf(j, now, s, played))).ToList();
            var allowed = rules.Where(x => x.R.Rule.Mode != Modes.Off).ToList();
            var notOffline = allowed.Where(x => nowTicks >= OfflineUntilTicks(x.Job.Service)).ToList();
            var ready = retryWaiting is null
                ? notOffline
                : notOffline.Where(x => !retryWaiting.Contains(x.Job.Id)).ToList();

            var best = ready.Count > 0
                ? ready.MaxBy(x => x.R.Rule.Strictness).R
                : allowed.Count > 0 ? allowed.MaxBy(x => x.R.Rule.Strictness).R : default;
            var active = ready.Count > 0
                ? ready.Where(x => x.R.Rule.Strictness == best.Rule.Strictness).Select(x => x.Job.Id).ToHashSet()
                : [];
            _runnable = active;
            var rule = ready.Count > 0 ? best.Rule : allowed.Count > 0 ? best.Rule : rules.Count > 0 ? rules[0].R.Rule : Segments(now)[0].Rule;

            if (s.LiveFirst && _traffic.Current.Sessions.Any(x => x.Client != Client && x.Active && x.MissSpeed > LiveMissSpeed))
                _liveUntil = now + LiveHold;

            var storageUntil = new DateTimeOffset(Interlocked.Read(ref _storageUntilTicks), TimeSpan.Zero);

            Gate gate;
            if (open.Count == 0) gate = new Gate(false, "idle", null, PausedRate, rule);
            else if (_gameMode.Active) gate = new Gate(false, "game_mode", null, PausedRate, rule);
            else if (allowed.Count == 0)
            {
                // everything waits: said as for the first download in the queue (its window, or the daily limit),
                // until the first moment any of them may go on
                var why = rules[0].R.Why ?? "window";
                var until = rules.Select(x => x.R.Until).Where(u => u is not null).DefaultIfEmpty(null).Min();
                gate = new Gate(false, why, until, PausedRate, rule);
            }
            else if (s.LiveFirst && now < _liveUntil) gate = new Gate(false, "live", null, PausedRate, rule);
            else if (notOffline.Count == 0)
            {
                var earliestOffline = allowed.Select(x => OfflineUntil(x.Job.Service)).Min();
                gate = new Gate(false, "offline", earliestOffline, PausedRate, rule);
            }
            else if (now < storageUntil) gate = new Gate(false, "storage", storageUntil, PausedRate, rule);
            else if (_cache.LimitBytes <= 0) gate = new Gate(false, "storage", null, PausedRate, rule);
            else gate = new Gate(true, null, best.Until, rule.CapBytesPerSecond ?? double.PositiveInfinity, rule);

            if (bytesLastSecond is { } achieved)
            {
                // Never feed prefill's own throttled _speed back as a hard ceiling; in Full mode run uncapped
                // so a stale low LineBytesPerSecond cannot trap the latency controller.
                var knownLine = _traffic.LineBytesPerSecond;
                var ceiling = rule.CapBytesPerSecond ?? (knownLine > 0 ? knownLine * 1.5 : 125_000_000);
                var uncapped = rule.CapBytesPerSecond is null;
                _latency.Update(now, achieved, ceiling, gate.Open && Connections > 0, uncapped);
            }
            if (gate.Open && s.LatencyControl)
                gate = gate with { Rate = _latency.Quiet(now) ? 1 : Math.Min(gate.Rate, _latency.Rate) };

            _gate = gate;
            _throttle.Rate = gate.Rate;
        }
    }

    /// <summary>
    /// Connections: more while the line takes more and nothing holds prefill back, fewer while the throttle
    /// is what limits (then extra connections only fill the modem's queue).
    /// </summary>
    private void Adapt()
    {
        if (!_gate.Open || Connections == 0) return;
        if (_settings.Current.LatencyControl && _latency.Quiet(_time.GetUtcNow())) return;
        if (_throttle.Limiting) _desired = Math.Max(2, _desired - 1);
        else if (Connections >= _desired && (_latency.QueueMs is not { } q || q < LatencyController.TargetMs / 2 || !_settings.Current.LatencyControl))
            _desired = Math.Min(MaxConnections, _desired + 1);
    }

    private void Spawn(CancellationToken ct)
    {
        while (_gate.Open && _runnable.Count > 0 && Volatile.Read(ref _workers) < _desired)
        {
            Interlocked.Increment(ref _workers);
            _ = Task.Run(() => WorkerAsync(ct), CancellationToken.None);
        }
    }

    private async Task ProbeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // once a second while loading, else now and then to keep the quiet baseline fresh
                var busy = Connections > 0 && _settings.Current.LatencyControl;
                var (server, rtt) = await _probe.MeasureSampleAsync(ct);
                _latency.Sample(server, rtt, _time.GetUtcNow());
                await Task.Delay(busy ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(10), _time, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                _log.LogDebug(e, "Latency probe failed");
                try { await Task.Delay(TimeSpan.FromSeconds(10), _time, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    // ------------------------------------------------------------------ workers
    private async Task WorkerAsync(CancellationToken ct)
    {
        try
        {
            // the disk just refused a slice: stop at once, not only when the gate closes with the next second
            while (!ct.IsCancellationRequested && !_appStopping.IsCancellationRequested && _gate.Open
                   && Volatile.Read(ref _workers) <= _desired && _time.GetUtcNow().UtcTicks >= Interlocked.Read(ref _storageUntilTicks))
            {
                var work = Take();
                if (work is null) break;
                await ProcessAsync(work.Value.Job, work.Value.Item, ct);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning(e, "Prefill worker stopped");
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        finally
        {
            Interlocked.Decrement(ref _workers);
        }
    }

    /// <summary>The next file to load: from the first runnable job that has one not already on its way.</summary>
    private (JobRow Job, ItemRow Item)? Take()
    {
        List<(JobRow Job, string State)>? completed = null;
        (JobRow Job, ItemRow Item)? picked = null;
        var needsWake = false;
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            var nowTicks = now.UtcTicks;
            var runnable = _runnable;
            foreach (var job in _store.Open())
            {
                if (job.State == JobStates.Paused) continue;
                // another download has the more generous rule right now (priority, or a window for it)
                if (!runnable.Contains(job.Id)) continue;
                // this service just entered offline backoff: stop taking items for it at once
                if (nowTicks < OfflineUntilTicks(job.Service))
                {
                    needsWake = true;
                    continue;
                }
                if (TakeFrom(job, now) is { } item)
                {
                    _jobRetryUntil.Remove(job.Id);
                    if (job.State == JobStates.Waiting) _store.Started(job.Id);
                    _inflight.Add(item.Id);
                    _inflightPerJob[job.Id] = _inflightPerJob.GetValueOrDefault(job.Id) + 1;
                    picked = (job, item);
                    break;
                }
                if (_inflightPerJob.GetValueOrDefault(job.Id) == 0)
                {
                    if (_store.NextItems(job.Id, 0, 1).Count == 0)
                    {
                        if (CompleteJobLocked(job) is { } state)
                            (completed ??= []).Add((job, state));
                    }
                    else
                    {
                        // Pending items exist, but all of them are waiting in _retryAt: record the earliest
                        // retry time so Evaluate stops spinning workers and lets other ready jobs run.
                        DateTimeOffset? earliest = null;
                        foreach (var (_, entry) in _retryAt)
                            if (entry.JobId == job.Id && entry.At > now && (earliest is null || entry.At < earliest))
                                earliest = entry.At;
                        if (earliest is { } until)
                        {
                            _jobRetryUntil[job.Id] = until;
                            needsWake = true;
                        }
                    }
                }
            }
        }
        if (completed is not null)
            foreach (var (job, state) in completed)
                AnnounceCompleted(job, state);
        if (needsWake) Wake();
        return picked;
    }

    private ItemRow? TakeFrom(JobRow job, DateTimeOffset now)
    {
        var cursor = _cursor.GetValueOrDefault(job.Id);
        var wrapped = cursor == 0;
        while (true)
        {
            var batch = _store.NextItems(job.Id, cursor, 64);
            if (batch.Count == 0)
            {
                // the end of the list: once more from the start for files that failed and may be retried now
                if (wrapped) return null;
                wrapped = true;
                cursor = 0;
                continue;
            }
            foreach (var item in batch)
            {
                cursor = item.Id;
                if (_inflight.Contains(item.Id)) continue;
                if (_retryAt.TryGetValue(item.Id, out var entry) && entry.At > now) continue;
                _retryAt.Remove(item.Id);
                _cursor[job.Id] = cursor;
                return item;
            }
        }
    }

    private void Release(JobRow job, ItemRow item)
    {
        lock (_lock)
        {
            // a file is let go of once, after its outcome is recorded; a second call changes nothing
            if (!_inflight.Remove(item.Id)) return;
            var n = _inflightPerJob.GetValueOrDefault(job.Id) - 1;
            if (n <= 0) _inflightPerJob.Remove(job.Id);
            else _inflightPerJob[job.Id] = n;
        }
    }

    private string? CompleteJobLocked(JobRow job)
    {
        var state = _store.Complete(job.Id);
        _cursor.Remove(job.Id);
        ClearJobRetryLocked(job.Id);
        _partial.TryRemove(job.Id, out _);
        _partialFetched.TryRemove(job.Id, out _);
        _headers.TryRemove(job.Id, out _);
        _signed.TryRemove(job.Id, out _);
        _signing.TryRemove(job.Id, out _);
        return state;
    }

    private void AnnounceCompleted(JobRow job, string state)
    {
        var done = _store.Get(job.Id) ?? job;
        _log.LogInformation("Prefill of {Title} {State}: {Gb:F2} GB from the internet", job.Title, state, done.BytesFetched / 1e9);
        try
        {
            JobFinished?.Invoke(new FinishedJob(job.Id, job.Service, job.GameId, state, job.Reason, (int)done.ItemsFailed));
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Handling the end of job {Id} failed", job.Id);
        }
        if (state == JobStates.Done)
            _notifier.Notify(
                job.Reason == "update" ? NoticeKind.UpdateCached : NoticeKind.DownloadFinished,
                t => t.JobDone(job.Title, job.Reason == "update", done.BytesDone, done.ItemsFailed));
        else
            _notifier.Notify(NoticeKind.Problem, t => t.JobFailed(job.Title, done.ItemsTotal));
        // the list of finished jobs doesn't grow for ever: after a month they go on their own
        _store.PruneFinished(_time.GetUtcNow().ToUnixTimeSeconds() - FinishedKeptDays * 86400L);
    }

    private enum Outcome { Done, Failed, Retry, Interrupted, Unstorable }

    private async Task ProcessAsync(JobRow job, ItemRow item, CancellationToken ct)
    {
        var outcome = Outcome.Interrupted;
        long partial = 0, fetched = 0;
        int? status = null;
        var hasSigner = _signers.TryGetValue(job.Service, out var signer);
        var hasHostPool = _hostPools.TryGetValue(job.Service, out var hostPool);
        var failedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        UpstreamRequest req = null!;
        string usedHost = item.Host;
        DateTimeOffset? usedSignedAt = null;

        async Task PrepareRequestAsync()
        {
            var picked = hasHostPool ? (hostPool!.PickHost(job.GameId, item.Host, failedHosts) ?? item.Host) : item.Host;
            var (signedUrl, signedAt) = await PathOfAsync(job, item, hasHostPool ? picked : null, failedHosts, ct);
            var hostFromSigner = !string.IsNullOrEmpty(signedUrl.Host) ? signedUrl.Host.ToLowerInvariant() : null;
            string usedPathAndQuery;
            if (hasHostPool)
            {
                if (hostFromSigner is not null && !failedHosts.Contains(hostFromSigner))
                {
                    usedHost = hostFromSigner;
                    usedPathAndQuery = signedUrl.PathAndQuery;
                }
                else if (hostFromSigner is null)
                {
                    usedHost = picked;
                    usedPathAndQuery = signedUrl.PathAndQuery;
                }
                else
                {
                    // Signer returned a host already in failedHosts: never forward hostA's signed query/tokens to hostB.
                    usedHost = picked;
                    usedPathAndQuery = string.Equals(picked, item.Host, StringComparison.OrdinalIgnoreCase)
                        ? item.Path
                        : CacheFiles.UriOf(item.Uri);
                }
            }
            else
            {
                usedHost = hostFromSigner ?? item.Host;
                usedPathAndQuery = signedUrl.PathAndQuery;
            }
            usedSignedAt = signedAt;
            // Cache key stays (job.Ident, item.Uri); only the upstream request host changes on failover/signing
            var key = new ObjectKey(job.Ident, item.Uri, job.Service, usedHost);
            req = new UpstreamRequest(key, usedPathAndQuery, _headers.GetOrAdd(job.Id, _ => job.HeaderList()));
        }

        void InvalidateSignedBatch(DateTimeOffset? signedAt, string? onlyHost = null)
        {
            if (signedAt is not { } at) return;
            // Only remove entries as old as (or older than) the signature THIS worker actually used,
            // atomically by key+value so a late failure never wipes a fresher batch already signed by another worker.
            if (_signed.TryGetValue(job.Id, out var map))
                foreach (var (uri, s) in map)
                    if (s.At <= at && (onlyHost is null || string.IsNullOrEmpty(s.Url.Host) || string.Equals(s.Url.Host, onlyHost, StringComparison.OrdinalIgnoreCase)))
                        map.TryRemove(KeyValuePair.Create(uri, s));
        }

        async Task<SliceResult> FetchSliceAsync(ObjectMeta? currentMeta, long idx)
        {
            var resigns = 0;
            var failovers = 0;
            var signerFailovers = 0;
            while (true)
            {
                if (hasSigner && usedSignedAt is { } sa && _time.GetUtcNow() - sa >= SignedFor)
                    await PrepareRequestAsync();

                SliceResult res;
                try
                {
                    res = await _fetcher.GetAsync(req, currentMeta, idx, _throttle);
                }
                catch (Exception e) when (e is IOException or HttpRequestException or UpstreamException or TimeoutException
                                          && !ct.IsCancellationRequested && !_appStopping.IsCancellationRequested)
                {
                    if (hasSigner)
                    {
                        signer!.ReportHostFailure(usedHost, null);
                        InvalidateSignedBatch(usedSignedAt, onlyHost: usedHost);
                    }
                    if (hasHostPool && failovers < MaxHostFailovers)
                    {
                        hostPool!.ReportFailure(usedHost, null);
                        failedHosts.Add(usedHost);
                        var nextHost = hostPool.PickHost(job.GameId, item.Host, failedHosts);
                        if (nextHost is not null && !failedHosts.Contains(nextHost))
                        {
                            failovers++;
                            await PrepareRequestAsync();
                            currentMeta = _cache.Find(job.Ident, item.Uri);
                            continue;
                        }
                    }
                    else if (hasSigner && signerFailovers < MaxHostFailovers)
                    {
                        var prevHost = usedHost;
                        failedHosts.Add(prevHost);
                        signerFailovers++;
                        await PrepareRequestAsync();
                        if (!string.Equals(usedHost, prevHost, StringComparison.OrdinalIgnoreCase))
                        {
                            currentMeta = _cache.Find(job.Ident, item.Uri);
                            continue;
                        }
                    }
                    throw;
                }

                if (res is StoredSlice or UncacheableSlice or UnstorableSlice) return res;

                if (res is FailedSlice f)
                {
                    // Expired signed address (401/403): invalidate only <= usedSignedAt, re-sign and retry this slice.
                    // Resets per slice so long multi-slice files survive arbitrary expiry cycles.
                    if (f.Status is 401 or 403 && hasSigner)
                    {
                        signer!.ReportHostFailure(usedHost, f.Status);
                        InvalidateSignedBatch(usedSignedAt);
                        if (resigns < MaxResign)
                        {
                            resigns++;
                            await PrepareRequestAsync();
                            currentMeta = _cache.Find(job.Ident, item.Uri);
                            continue;
                        }
                    }

                    // CDN host pool failover on host-specific HTTP errors (401/403/404/408/429/5xx)
                    if (hasHostPool && failovers < MaxHostFailovers && f.Status is 401 or 403 or 404 or 408 or 429 or >= 500)
                    {
                        if (hasSigner)
                        {
                            signer!.ReportHostFailure(usedHost, f.Status);
                            InvalidateSignedBatch(usedSignedAt, onlyHost: usedHost);
                        }
                        hostPool!.ReportFailure(usedHost, f.Status);
                        failedHosts.Add(usedHost);
                        var nextHost = hostPool.PickHost(job.GameId, item.Host, failedHosts);
                        if (nextHost is not null && !failedHosts.Contains(nextHost))
                        {
                            failovers++;
                            await PrepareRequestAsync();
                            currentMeta = _cache.Find(job.Ident, item.Uri);
                            continue;
                        }
                    }
                    else if (hasSigner && f.Status is 404 or 408 or 429 or >= 500)
                    {
                        // Report host failure, evict cached signed entries pointing at the bad host, and retry immediately if the signer switches hosts.
                        var prevHost = usedHost;
                        failedHosts.Add(prevHost);
                        signer!.ReportHostFailure(prevHost, f.Status);
                        InvalidateSignedBatch(usedSignedAt, onlyHost: prevHost);
                        if (signerFailovers < MaxHostFailovers)
                        {
                            signerFailovers++;
                            await PrepareRequestAsync();
                            if (!string.Equals(usedHost, prevHost, StringComparison.OrdinalIgnoreCase))
                            {
                                currentMeta = _cache.Find(job.Ident, item.Uri);
                                continue;
                            }
                        }
                    }
                }

                return res;
            }
        }

        try
        {
            await PrepareRequestAsync();
            using var scope = _traffic.Begin(Client, job.Service, usedHost, item.Uri, daily: false);
            var meta = _cache.Find(job.Ident, item.Uri);
            var objectId = meta?.Id;
            var have = meta is null ? new Dictionary<long, long>() : _store.CachedSlices(meta.Id);
            var total = meta?.Total;
            // parts of the file only (Battle.net archives): the rest is never asked for by a PC
            var wanted = item.Slices is { } spec ? SliceSpec.Parse(spec).ToHashSet() : null;
            if (wanted is not null)
                foreach (var idx in have.Keys.ToList())
                    if (!wanted.Contains(idx)) have.Remove(idx);
            var probe = wanted is { Count: > 0 } ? wanted.Min() : 0;

            var fetchedWhole = false;

            // a slice that is there or arrived: count it for the job's progress
            void Got(StoredSlice s)
            {
                if (!s.FromCache && s.WholeObject) fetchedWhole = true;
                partial += s.Location.Size;
                _partial.AddOrUpdate(job.Id, s.Location.Size, (_, v) => v + s.Location.Size);
                if (s.FromCache && !fetchedWhole) return;
                fetched += s.Location.Size;
                _partialFetched.AddOrUpdate(job.Id, s.Location.Size, (_, v) => v + s.Location.Size);
                scope.Miss(s.Location.Size);
            }

            if (total is null)
            {
                // size unknown: the first slice tells (the first one wanted, for parts of a file)
                var first = await FetchSliceAsync(meta, probe);
                if (first is not StoredSlice s0)
                {
                    (outcome, status) = Judge(first);
                    return;
                }
                if (objectId != s0.ObjectId) have.Clear();
                objectId = s0.ObjectId;
                Got(s0);
                have[probe] = s0.Location.Size;
                total = s0.Total ?? _cache.Find(job.Ident, item.Uri)?.Total;
                if (total is null)
                {
                    outcome = Outcome.Retry;
                    return;
                }
            }
            else
            {
                foreach (var (_, got) in have)
                {
                    partial += got;
                    _partial.AddOrUpdate(job.Id, got, (_, v) => v + got);
                }
            }
            var count = total == 0 ? 1 : (total.Value + CacheStore.SliceSize - 1) / CacheStore.SliceSize;
            var size = wanted is null
                ? total.Value
                : wanted.Where(i => i < count).Sum(i => Math.Min(CacheStore.SliceSize, total.Value - i * CacheStore.SliceSize));
            _store.LearnSize(item, size, have.Values.Sum());

            var restarted = false;
            for (long idx = 0; idx < count; idx++)
            {
                if (have.ContainsKey(idx) || (wanted is not null && !wanted.Contains(idx))) continue;
                // paused meanwhile (game mode, a PC, the window closed, the job paused): this file waits
                if (!fetchedWhole && (!_gate.Open || !_runnable.Contains(job.Id))) return;
                // looked up again: a PC may have loaded this slice a moment ago, then it isn't fetched twice
                var r = await FetchSliceAsync(_cache.Find(job.Ident, item.Uri), idx);
                if (r is not StoredSlice s)
                {
                    (outcome, status) = Judge(r);
                    return;
                }
                if (s.ObjectId != objectId)
                {
                    // A changed ETag or Last-Modified can replace the object between ranges.
                    // Only slices of the new object count. Keep the actual traffic in fetched.
                    if (restarted || s.Total != total)
                    {
                        outcome = Outcome.Retry;
                        return;
                    }
                    restarted = true;
                    objectId = s.ObjectId;
                    have.Clear();
                    have[idx] = s.Location.Size;
                    _partial.AddOrUpdate(job.Id, 0, (_, v) => Math.Max(0, v - partial));
                    partial = 0;
                    fetchedWhole = false;
                    idx = -1; // scan again from zero, including any earlier slices that were discarded
                }
                Got(s);
            }

            _store.FinishItem(item, ok: true, size, fetched, null);
            outcome = Outcome.Done;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _appStopping.IsCancellationRequested)
        {
            outcome = Outcome.Interrupted;
        }
        catch (Exception e) when (e is IOException or HttpRequestException or UpstreamException or Microsoft.Data.Sqlite.SqliteException
                                       or InvalidDataException or TimeoutException)
        {
            _log.LogDebug(e, "Prefill of {Host}{Path} failed", usedHost, item.Path);
            outcome = Outcome.Retry;
        }
        catch (Exception e) when (e is not OperationCanceledException || (!ct.IsCancellationRequested && !_appStopping.IsCancellationRequested))
        {
            // something nobody expected: this file waits and is tried again, the queue goes on
            _log.LogWarning(e, "Prefill of {Host}{Path} failed", usedHost, item.Path);
            outcome = Outcome.Retry;
        }
        finally
        {
            _partial.AddOrUpdate(job.Id, 0, (_, v) => Math.Max(0, v - partial));
            _partialFetched.AddOrUpdate(job.Id, 0, (_, v) => Math.Max(0, v - fetched));
            var itemFinished = outcome == Outcome.Done;
            try
            {
                itemFinished = After(job, item, outcome, status);
            }
            catch (Exception e)
            {
                // the database busy at that very moment: the file is let go of all the same, so it is tried again
                _log.LogWarning(e, "Recording the prefill of {Host}{Path} failed", usedHost, item.Path);
            }
            Release(job, item);
            if (itemFinished) CompleteIfLast(job);
        }
    }

    /// <summary>The job's last file is through: the job is complete.</summary>
    private void CompleteIfLast(JobRow job)
    {
        try
        {
            string? state = null;
            lock (_lock)
                if (_inflightPerJob.GetValueOrDefault(job.Id) == 0 && _store.NextItems(job.Id, 0, 1).Count == 0)
                    state = CompleteJobLocked(job);
            if (state is not null) AnnounceCompleted(job, state);
        }
        catch (Exception e)
        {
            // the database busy: Take finds the finished job on one of its next rounds
            _log.LogWarning(e, "Completing prefill job {Job} failed", job.Id);
        }
    }

    /// <summary>
    /// The address to download an item from. Platforms whose CDN wants signed addresses (Ubisoft) sign
    /// them just before the download, a batch of the job's next items at a time.
    /// </summary>
    private async Task<(SignedUrl Url, DateTimeOffset? SignedAt)> PathOfAsync(
        JobRow job, ItemRow item, string? preferredHost, IReadOnlySet<string>? failedHosts, CancellationToken ct)
    {
        if (!_signers.TryGetValue(job.Service, out var signer)) return (new SignedUrl(item.Path), null);
        var map = _signed.GetOrAdd(job.Id, _ => new());
        var hasFailed = failedHosts is { Count: > 0 };
        bool Usable(SignedUrl url) => !hasFailed || (!string.IsNullOrEmpty(url.Host) && !failedHosts!.Contains(url.Host));
        bool Fresh(string uri, out SignedUrl url, out DateTimeOffset at)
        {
            var ok = map.TryGetValue(uri, out var s) && _time.GetUtcNow() - s.At < SignedFor && Usable(s.Url);
            url = ok ? s.Url : null!;
            at = ok ? s.At : default;
            return ok;
        }
        if (Fresh(item.Uri, out var known, out var knownAt)) return (known, knownAt);
        var gate = _signing.GetOrAdd(job.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (Fresh(item.Uri, out known, out knownAt)) return (known, knownAt);
            var batch = new List<string> { item.Uri };
            // from a little before this item: the other workers are on its neighbours right now
            batch.AddRange(_store.NextItems(job.Id, Math.Max(0, item.Id - 64), SignBatch).Select(i => i.Uri).Where(u => !Fresh(u, out _, out _)));
            IReadOnlyDictionary<string, SignedUrl> signed;
            try
            {
                var distinct = batch.Distinct(StringComparer.Ordinal).Take(SignBatch).ToList();
                signed = hasFailed || preferredHost is not null
                    ? await signer.SignUrlsAsync(job.GameId, distinct, preferredHost, failedHosts, ct)
                    : await signer.SignUrlsAsync(job.GameId, distinct, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || (!ct.IsCancellationRequested && !_appStopping.IsCancellationRequested))
            {
                // whatever the platform answers (no account signed in, its service not reached): the file waits and is tried again
                throw new IOException($"{item.Uri} could not be signed: {e.Message}", e);
            }
            var at = _time.GetUtcNow();
            foreach (var (uri, url) in signed)
                if (!hasFailed || string.IsNullOrEmpty(url.Host) || !failedHosts!.Contains(url.Host))
                    map[uri] = (url, at);
            return signed.TryGetValue(item.Uri, out var direct) ? (direct, at) : throw new IOException($"{item.Uri} could not be signed");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Gone or forbidden is final; a server error or a broken line is tried again later.</summary>
    private static (Outcome, int?) Judge(SliceResult r) => r switch
    {
        FailedSlice { Status: >= 400 and < 500 and not 408 and not 429 } f => (Outcome.Failed, f.Status),
        FailedSlice f => (Outcome.Retry, f.Status),
        // the server doesn't do ranges for a large file: PCs get it passed through, there is nothing to cache
        UncacheableSlice => (Outcome.Failed, null),
        // the cache's disk can't take it right now: not this file's fault, prefill waits for the disk
        UnstorableSlice => (Outcome.Unstorable, null),
        _ => (Outcome.Retry, null),
    };

    /// <summary>How long prefill waits when the cache can't store what it loads (disk full or read-only).</summary>
    private static readonly TimeSpan StorageWait = TimeSpan.FromMinutes(2);

    /// <summary>Records an item's outcome; returns true when the item reached a final state (done or failed).</summary>
    private bool After(JobRow job, ItemRow item, Outcome outcome, int? status)
    {
        var now = _time.GetUtcNow();
        switch (outcome)
        {
            case Outcome.Done:
                if (_serviceBackoff.TryGetValue(job.Service, out var okBackoff))
                    Volatile.Write(ref okBackoff.Streak, 0);
                return true;
            case Outcome.Failed:
                _store.FinishItem(item, ok: false, item.Size, 0, status);
                _log.LogInformation("Prefill gave up on {Host}{Path}: {Status}", item.Host, item.Path, status?.ToString() ?? "uncacheable");
                return true;
            case Outcome.Retry:
                if (_store.Attempted(item.Id) is not { } attempts) return false;
                var exhausted = attempts >= MaxAttempts;
                if (exhausted)
                    _store.FinishItem(item, ok: false, item.Size, 0, status);
                else
                    lock (_lock) _retryAt[item.Id] = (job.Id, now + TimeSpan.FromSeconds(30 * attempts));
                // several failures in a row on this service: wait a little for it without blocking other platforms
                var b = _serviceBackoff.GetOrAdd(job.Service, _ => new ServiceBackoff());
                var streak = Interlocked.Increment(ref b.Streak);
                if (streak >= 4)
                {
                    var prevOffline = Interlocked.Read(ref b.OfflineUntilTicks);
                    if (prevOffline < now.UtcTicks)
                    {
                        var until = now + TimeSpan.FromMinutes(Math.Min(10, streak - 3));
                        if (Interlocked.CompareExchange(ref b.OfflineUntilTicks, until.UtcTicks, prevOffline) == prevOffline)
                        {
                            _log.LogInformation("Prefill for {Service} pauses until {Until}: downloads keep failing", job.Service, until.ToLocalTime());
                            Wake();
                        }
                    }
                }
                return exhausted;
            case Outcome.Unstorable:
                // no attempt counted: the file is fine, the disk isn't. Everything waits a little, then tries again
                lock (_lock) _retryAt[item.Id] = (job.Id, now + StorageWait);
                var prev = Interlocked.Read(ref _storageUntilTicks);
                if (prev < now.UtcTicks)
                {
                    var until = now + StorageWait;
                    if (Interlocked.CompareExchange(ref _storageUntilTicks, until.UtcTicks, prev) == prev)
                    {
                        _log.LogInformation("Prefill pauses until {Until}: the cache can't store downloads ({Problem})", until.ToLocalTime(), _cache.WriteProblem);
                        Wake();
                    }
                }
                return false;
            default:
                return false;
        }
    }

    public override void Dispose()
    {
        _gameMode.Changed -= Wake;
        base.Dispose();
    }
}
