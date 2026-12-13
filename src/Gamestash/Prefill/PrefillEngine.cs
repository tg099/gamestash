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
    private readonly Dictionary<long, DateTimeOffset> _retryAt = [];
    private readonly ConcurrentDictionary<long, long> _partial = new();
    private readonly ConcurrentDictionary<long, long> _partialFetched = new();
    private readonly ConcurrentDictionary<long, IReadOnlyList<KeyValuePair<string, string[]>>> _headers = new();
    private readonly Dictionary<string, IUrlSigner> _signers;
    // signed addresses per job: asked for in batches just before they're needed, and only used for a while
    private readonly ConcurrentDictionary<long, ConcurrentDictionary<string, (string Path, DateTimeOffset At)>> _signed = new();
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _signing = new();
    private static readonly TimeSpan SignedFor = TimeSpan.FromMinutes(15);
    private const int SignBatch = 256;
    private const int MaxResign = 3;
    private readonly ConcurrentDictionary<long, int> _resigned = new();
    private volatile HashSet<long> _runnable = [];
    private int _workers;
    private int _desired = 3;
    private double _speed;
    private long _lastBytes;
    private int _failStreak;
    private readonly Lock _evalLock = new();
    private DateTimeOffset _liveUntil = DateTimeOffset.MinValue;
    private long _offlineUntilTicks = DateTimeOffset.MinValue.UtcTicks;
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
        QueueOrder order, TimeProvider time, ILogger<PrefillEngine> log, IEnumerable<IUrlSigner>? signers = null, PlayLog? plays = null)
    {
        _plays = plays;
        _today = settings.LoadToday();
        _signers = (signers ?? []).ToDictionary(x => x.Service, StringComparer.Ordinal);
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
        lock (_lock) _cursor.Remove(jobId);
        _partial.TryRemove(jobId, out _);
        _partialFetched.TryRemove(jobId, out _);
        _headers.TryRemove(jobId, out _);
        _signed.TryRemove(jobId, out _);
        _signing.TryRemove(jobId, out _);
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

    /// <summary>The line's speed as learned from downloads, else what prefill itself managed.</summary>
    private double LineSpeed() => _traffic.LineBytesPerSecond > 0 ? _traffic.LineBytesPerSecond : _speed;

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

    private void Evaluate(long? bytesLastSecond)
    {
        lock (_evalLock)
        {
            var now = _time.GetUtcNow();
            var s = _settings.Current;
            var open = _store.Open().Where(j => j.State != JobStates.Paused).ToList();

            // each download's own rule: windows can be limited to some downloads, some have priority. Those
            // with the most generous rule load (with priority: alone, at full speed); the others wait.
            IReadOnlySet<(string, string)> played = s.Rules.Played && _plays is { } p
                ? p.Since(p.Today - s.Rules.PlayedDays + 1).Keys.ToHashSet()
                : new HashSet<(string, string)>();
            var rules = open.Select(j => (Job: j, R: RuleOf(j, now, s, played))).ToList();
            var allowed = rules.Where(x => x.R.Rule.Mode != Modes.Off).ToList();
            var best = allowed.Count > 0 ? allowed.MaxBy(x => x.R.Rule.Strictness).R : default;
            var active = allowed.Where(x => x.R.Rule.Strictness == best.Rule.Strictness).Select(x => x.Job.Id).ToHashSet();
            _runnable = active;
            var rule = allowed.Count > 0 ? best.Rule : rules.Count > 0 ? rules[0].R.Rule : Segments(now)[0].Rule;

            if (s.LiveFirst && _traffic.Current.Sessions.Any(x => x.Client != Client && x.Active && x.MissSpeed > LiveMissSpeed))
                _liveUntil = now + LiveHold;

            var offlineUntil = new DateTimeOffset(Interlocked.Read(ref _offlineUntilTicks), TimeSpan.Zero);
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
            else if (now < offlineUntil) gate = new Gate(false, "offline", offlineUntil, PausedRate, rule);
            else if (now < storageUntil) gate = new Gate(false, "storage", storageUntil, PausedRate, rule);
            else gate = new Gate(true, null, best.Until, rule.CapBytesPerSecond ?? double.PositiveInfinity, rule);

            if (bytesLastSecond is { } achieved)
            {
                var line = LineSpeed();
                var ceiling = rule.CapBytesPerSecond ?? (line > 0 ? line * 1.5 : 125_000_000);
                _latency.Update(now, achieved, ceiling, gate.Open && Connections > 0);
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
                var rtt = await _probe.MeasureAsync(ct);
                _latency.Sample(rtt, _time.GetUtcNow());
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
            while (!ct.IsCancellationRequested && _gate.Open && Volatile.Read(ref _workers) <= _desired && _time.GetUtcNow().UtcTicks >= Interlocked.Read(ref _storageUntilTicks))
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
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            var runnable = _runnable;
            foreach (var job in _store.Open())
            {
                if (job.State == JobStates.Paused) continue;
                // another download has the more generous rule right now (priority, or a window for it)
                if (!runnable.Contains(job.Id)) continue;
                if (TakeFrom(job, now) is { } item)
                {
                    if (job.State == JobStates.Waiting) _store.Started(job.Id);
                    _inflight.Add(item.Id);
                    _inflightPerJob[job.Id] = _inflightPerJob.GetValueOrDefault(job.Id) + 1;
                    picked = (job, item);
                    break;
                }
                if (_inflightPerJob.GetValueOrDefault(job.Id) == 0 && _store.NextItems(job.Id, 0, 1).Count == 0
                    && CompleteJobLocked(job) is { } state)
                    (completed ??= []).Add((job, state));
            }
        }
        if (completed is not null)
            foreach (var (job, state) in completed)
                AnnounceCompleted(job, state);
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
                if (_retryAt.TryGetValue(item.Id, out var at) && at > now) continue;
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
        _partial.TryRemove(job.Id, out _);
        _partialFetched.TryRemove(job.Id, out _);
        _headers.TryRemove(job.Id, out _);
        _signed.TryRemove(job.Id, out _);
        _signing.TryRemove(job.Id, out _);
        return state;
    }

    private void AnnounceCompleted(JobRow job, string state)
    {
        // the list of finished jobs doesn't grow for ever: after a month they go on their own
        _store.PruneFinished(_time.GetUtcNow().ToUnixTimeSeconds() - FinishedKeptDays * 86400L);
        var done = _store.Get(job.Id) ?? job;
        _log.LogInformation("Prefill of {Title} {State}: {Gb:F2} GB from the internet", job.Title, state, done.BytesFetched / 1e9);
        try
        {
            JobFinished?.Invoke(new FinishedJob(job.Id, job.Service, job.GameId, state, job.Reason));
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
    }

    private enum Outcome { Done, Failed, Retry, Interrupted, Resign, Unstorable }

    private async Task ProcessAsync(JobRow job, ItemRow item, CancellationToken ct)
    {
        var outcome = Outcome.Interrupted;
        long partial = 0, fetched = 0;
        int? status = null;
        try
        {
            var key = new ObjectKey(job.Ident, item.Uri, job.Service, item.Host);
            var req = new UpstreamRequest(key, await PathOfAsync(job, item, ct), _headers.GetOrAdd(job.Id, _ => job.HeaderList()));
            using var scope = _traffic.Begin(Client, job.Service, item.Host, item.Uri, daily: false);
            var meta = _cache.Find(key.Ident, key.Uri);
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
                var first = await _fetcher.GetAsync(req, meta, probe, _throttle);
                if (first is not StoredSlice s0)
                {
                    (outcome, status) = Judge(first);
                    return;
                }
                Got(s0);
                have[probe] = s0.Location.Size;
                total = s0.Total ?? _cache.Find(key.Ident, key.Uri)?.Total;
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

            for (long idx = 0; idx < count; idx++)
            {
                if (have.ContainsKey(idx) || (wanted is not null && !wanted.Contains(idx))) continue;
                // paused meanwhile (game mode, a PC, the window closed, the job paused): this file waits
                if (!fetchedWhole && (!_gate.Open || !_runnable.Contains(job.Id))) return;
                // looked up again: a PC may have loaded this slice a moment ago, then it isn't fetched twice
                var r = await _fetcher.GetAsync(req, _cache.Find(key.Ident, key.Uri), idx, _throttle);
                if (r is not StoredSlice s)
                {
                    (outcome, status) = Judge(r);
                    return;
                }
                Got(s);
            }

            _store.FinishItem(item, ok: true, size, fetched, null);
            outcome = Outcome.Done;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = Outcome.Interrupted;
        }
        catch (Exception e) when (e is IOException or HttpRequestException or UpstreamException or Microsoft.Data.Sqlite.SqliteException
                                       or InvalidDataException or TimeoutException)
        {
            _log.LogDebug(e, "Prefill of {Host}{Path} failed", item.Host, item.Path);
            outcome = Outcome.Retry;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // something nobody expected: this file waits and is tried again, the queue goes on
            _log.LogWarning(e, "Prefill of {Host}{Path} failed", item.Host, item.Path);
            outcome = Outcome.Retry;
        }
        finally
        {
            // a signed address the CDN refused has expired: signed again and tried at once, a few times,
            // without counting as a failure (a whole batch expiring isn't the internet being away)
            if (outcome == Outcome.Failed && status is 401 or 403 && _signers.ContainsKey(job.Service))
            {
                // the whole batch it was signed with has expired too: signed again together, not one file at a time
                if (_signed.TryGetValue(job.Id, out var map) && map.TryGetValue(item.Uri, out var refused))
                    foreach (var (uri, s) in map)
                        if (s.At <= refused.At) map.TryRemove(uri, out _);
                if (_resigned.AddOrUpdate(item.Id, 1, (_, n) => n + 1) <= MaxResign) outcome = Outcome.Resign;
            }
            _partial.AddOrUpdate(job.Id, 0, (_, v) => Math.Max(0, v - partial));
            _partialFetched.AddOrUpdate(job.Id, 0, (_, v) => Math.Max(0, v - fetched));
            try
            {
                After(job, item, outcome, status);
            }
            catch (Exception e)
            {
                // the database busy at that very moment: the file is let go of all the same, so it is tried again
                _log.LogWarning(e, "Recording the prefill of {Host}{Path} failed", item.Host, item.Path);
            }
            Release(job, item);
            if (outcome is Outcome.Done or Outcome.Failed) CompleteIfLast(job);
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
    private async Task<string> PathOfAsync(JobRow job, ItemRow item, CancellationToken ct)
    {
        if (!_signers.TryGetValue(job.Service, out var signer)) return item.Path;
        var map = _signed.GetOrAdd(job.Id, _ => new());
        bool Fresh(string uri, out string path)
        {
            var ok = map.TryGetValue(uri, out var s) && _time.GetUtcNow() - s.At < SignedFor;
            path = ok ? s.Path : "";
            return ok;
        }
        if (Fresh(item.Uri, out var known)) return known;
        var gate = _signing.GetOrAdd(job.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (Fresh(item.Uri, out known)) return known;
            var batch = new List<string> { item.Uri };
            // from a little before this item: the other workers are on its neighbours right now
            batch.AddRange(_store.NextItems(job.Id, Math.Max(0, item.Id - 64), SignBatch).Select(i => i.Uri).Where(u => !Fresh(u, out _)));
            IReadOnlyDictionary<string, string> signed;
            try
            {
                signed = await signer.SignAsync(job.GameId, batch.Distinct(StringComparer.Ordinal).Take(SignBatch).ToList(), ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // whatever the platform answers (no account signed in, its service not reached): the file waits and is tried again
                throw new IOException($"{item.Uri} could not be signed: {e.Message}", e);
            }
            var at = _time.GetUtcNow();
            foreach (var (uri, path) in signed) map[uri] = (path, at);
            return Fresh(item.Uri, out known) ? known : throw new IOException($"{item.Uri} could not be signed");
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

    private void After(JobRow job, ItemRow item, Outcome outcome, int? status)
    {
        var now = _time.GetUtcNow();
        if (outcome is not Outcome.Resign) _resigned.TryRemove(item.Id, out _);
        switch (outcome)
        {
            case Outcome.Done:
                _failStreak = 0;
                break;
            case Outcome.Failed:
                _store.FinishItem(item, ok: false, item.Size, 0, status);
                _log.LogInformation("Prefill gave up on {Host}{Path}: {Status}", item.Host, item.Path, status?.ToString() ?? "uncacheable");
                break;
            case Outcome.Retry:
                if (_store.Attempted(item.Id) is not { } attempts) break;
                if (attempts >= MaxAttempts)
                    _store.FinishItem(item, ok: false, item.Size, 0, status);
                else
                    lock (_lock) _retryAt[item.Id] = now + TimeSpan.FromSeconds(30 * attempts);
                // several failures in a row: the internet or the CDN is away, wait a little before trying again
                var streak = Interlocked.Increment(ref _failStreak);
                if (streak >= 4)
                {
                    var until = now + TimeSpan.FromMinutes(Math.Min(10, streak - 3));
                    Interlocked.Exchange(ref _offlineUntilTicks, until.UtcTicks);
                    _log.LogInformation("Prefill pauses until {Until}: downloads keep failing", until.ToLocalTime());
                }
                break;
            case Outcome.Unstorable:
                // no attempt counted: the file is fine, the disk isn't. Everything waits a little, then tries again
                lock (_lock) _retryAt[item.Id] = now + StorageWait;
                var prev = Interlocked.Read(ref _storageUntilTicks);
                if (prev < now.UtcTicks)
                {
                    var until = now + StorageWait;
                    if (Interlocked.CompareExchange(ref _storageUntilTicks, until.UtcTicks, prev) == prev)
                        _log.LogInformation("Prefill pauses until {Until}: the cache can't store downloads ({Problem})", until.ToLocalTime(), _cache.WriteProblem);
                }
                break;
        }
    }

    public override void Dispose()
    {
        _gameMode.Changed -= Wake;
        base.Dispose();
    }
}
