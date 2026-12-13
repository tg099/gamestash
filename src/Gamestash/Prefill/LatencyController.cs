namespace Gamestash.Prefill;

/// <summary>
/// Keeps the line usable for everyone without a fixed limit, in the spirit of LEDBAT (RFC 6817, the way
/// BitTorrent and OS updates stay in the background). A full line shows up as rising round-trip time
/// long before anything breaks: the modem's buffer fills. So the controller learns the round-trip time
/// of the quiet line (the lowest of the last 30 minutes) and steers the prefill rate so that the extra
/// delay (the queue in the modem) stays small:
///   below half the target it ramps up, the closer to the target the slower, and only carefully near
///   the rate at which the line filled up last time;
///   between half the target and the target it holds;
///   above the target it goes below what actually got through, by as much as drains the queue in two
///   seconds (what got through is what the line had left for prefill);
///   far above (or when probes get lost) it halves at once.
/// Decisions use the latest probe as it is: a stray slow answer costs a moment of holding back, a late
/// reaction would cost everyone a filled modem buffer. Every few minutes of loading it pauses for a
/// moment to see the quiet line again, so the baseline can't creep up with its own queue. Pure logic,
/// driven by <see cref="Sample"/> and <see cref="Update"/>; time comes from the caller, so it can be
/// tested against a simulated line.
/// </summary>
public sealed class LatencyController
{
    /// <summary>Extra delay that is still fine for video calls and games (ms).</summary>
    public const double TargetMs = 25;
    /// <summary>Extra delay at which it halves at once (ms).</summary>
    public const double HardMs = 150;
    public const double MinRate = 32 * 1024;
    /// <summary>Safety upper bound when running uncapped (1 GiB/s).</summary>
    public const double MaxUncappedRate = 1L << 30;
    private const int BaseMinutes = 30;
    private const double DrainSeconds = 2;
    private static readonly TimeSpan QuietEvery = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan QuietFor = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan QuietGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CutEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LossWindow = TimeSpan.FromSeconds(4);

    private readonly Lock _lock = new();
    // per-server 30-minute rolling minimum RTT so multiple DNS servers with different latencies don't fight each other
    private readonly Dictionary<string, LinkedList<(long Minute, double Min)>> _bases = new(StringComparer.Ordinal);
    private readonly Queue<(DateTimeOffset At, double? Ms)> _recent = new();
    private DateTimeOffset _lastCut = DateTimeOffset.MinValue;
    private DateTimeOffset _loadedSince = DateTimeOffset.MinValue;
    private DateTimeOffset _quietUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _quietGraceUntil = DateTimeOffset.MinValue;
    private double _rate = -1;
    /// <summary>What got through when the line last filled up; ramping near it goes slowly.</summary>
    private double _knee = -1;

    public enum Phase { Learning, Rising, Holding, Backing, Quiet }

    /// <summary>The round-trip time of the quiet line for the most recently probed server (ms), null until measured.</summary>
    public double? BaseMs { get; private set; }

    /// <summary>The round-trip time now (the latest answer, ms).</summary>
    public double? CurrentMs { get; private set; }

    public Phase State { get; private set; } = Phase.Learning;

    /// <summary>The rate prefill may use now (bytes per second); infinity while no baseline or initial rate is established.</summary>
    public double Rate
    {
        get
        {
            lock (_lock) return BaseMs is null || _rate < 0 ? double.PositiveInfinity : _rate;
        }
    }

    public double? QueueMs
    {
        get
        {
            lock (_lock) return BaseMs is { } b && CurrentMs is { } c ? Math.Max(0, c - b) : null;
        }
    }

    /// <summary>One probe: its round-trip time, or null when the answer never came (lost: the line is full).</summary>
    public void Sample(double? rttMs, DateTimeOffset now) => Sample("default", rttMs, now);

    /// <summary>One probe against a named server, keeping per-server baselines separate.</summary>
    public void Sample(string server, double? rttMs, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (rttMs is { } ms)
            {
                // First valid baseline ever: discard pre-baseline failed probes so startup/blocked-UDP
                // losses don't immediately halve the rate the moment probes begin succeeding.
                if (BaseMs is null) _recent.Clear();
                if (!_bases.TryGetValue(server, out var list)) _bases[server] = list = new();
                var minute = now.ToUnixTimeSeconds() / 60;
                if (list.Last is { } last && last.Value.Minute == minute)
                    last.Value = (minute, Math.Min(last.Value.Min, ms));
                else
                    list.AddLast((minute, ms));
                while (list.First is { } first && first.Value.Minute <= minute - BaseMinutes) list.RemoveFirst();
                BaseMs = list.Min(b => b.Min);
                CurrentMs = ms;
            }
            _recent.Enqueue((now, rttMs));
            PruneRecentLocked(now);
        }
    }

    private void PruneRecentLocked(DateTimeOffset now)
    {
        while (_recent.Count > 0 && now - _recent.Peek().At > LossWindow) _recent.Dequeue();
    }

    /// <summary>A moment without loading is due (or going on), to see the quiet line.</summary>
    public bool Quiet(DateTimeOffset now)
    {
        lock (_lock) return BaseMs is not null && now < _quietUntil;
    }

    /// <summary>
    /// Once a second: the new rate. <paramref name="achieved"/> is what prefill actually loaded in the last
    /// second, <paramref name="ceiling"/> the configured cap or initial scale estimate, <paramref name="loading"/>
    /// whether prefill was allowed to run at all, and <paramref name="uncapped"/> true in Full mode so a stale
    /// line-speed estimate cannot trap the rate below actual link capacity.
    /// </summary>
    public double Update(DateTimeOffset now, double achieved, double ceiling, bool loading, bool uncapped = false)
    {
        lock (_lock)
        {
            if (!double.IsFinite(achieved) || achieved < 0) achieved = 0;
            PruneRecentLocked(now);
            ceiling = Math.Max(ceiling, MinRate);
            var upper = uncapped ? Math.Max(ceiling, MaxUncappedRate) : ceiling;
            var scale = uncapped
                ? Math.Max(ceiling, Math.Max(_rate > 0 ? _rate * 1.5 : 0, achieved * 1.5))
                : ceiling;
            // a step of 2 % of what the line can do, per second: from nothing to full in under a minute,
            // and an overshoot that the modem's buffer absorbs in a few milliseconds
            var step = Math.Max(scale * 0.02, 32 * 1024);

            // Never measured a baseline (e.g. UDP/53 blocked or resolver refuses . SOA):
            // do not cut to MinRate or pause for quiet probes; stay unthrottled until a probe works.
            if (BaseMs is null || CurrentMs is null)
            {
                if (!loading) _loadedSince = DateTimeOffset.MinValue;
                State = Phase.Learning;
                return double.PositiveInfinity;
            }

            if (_rate < 0)
                _rate = achieved > MinRate
                    ? Math.Clamp(achieved, MinRate, upper)
                    : Math.Min(upper, Math.Max(step * 8, MinRate));

            if (!loading)
            {
                _loadedSince = DateTimeOffset.MinValue;
                State = Phase.Holding;
                return Rate;
            }
            if (_loadedSince == DateTimeOffset.MinValue) _loadedSince = now;

            if (now < _quietUntil)
            {
                State = Phase.Quiet;
                return Rate;
            }
            if (now - _loadedSince >= QuietEvery)
            {
                // the line has been busy with prefill for a while: look at it quiet once more
                _loadedSince = now + QuietFor;
                _quietUntil = now + QuietFor;
                _quietGraceUntil = now + QuietFor + QuietGrace;
                State = Phase.Quiet;
                return Rate;
            }

            var lost = _recent.Count(r => r.Ms is null) >= 2;
            var queue = Math.Max(0, CurrentMs.Value - BaseMs.Value);

            // Right after a quiet pause, achieved reflects the quiet second (≈0): preserve _rate
            // instead of letting anti-windup or _knee crush it to 8 % of ceiling.
            if (now < _quietGraceUntil)
            {
                if (lost || queue > HardMs)
                {
                    State = Phase.Backing;
                    Cut(now);
                }
                else
                {
                    State = Phase.Holding;
                }
                _rate = Math.Clamp(_rate, MinRate, upper);
                return Rate;
            }

            if (lost || queue > HardMs)
            {
                State = Phase.Backing;
                if (achieved > 0) _knee = achieved;
                Cut(now);
            }
            else if (queue > TargetMs)
            {
                // the line is full: what got through is all there is; a little less drains the queue
                _knee = Math.Max(achieved, MinRate);
                var drain = Math.Min(0.5, (queue - TargetMs / 2) / 1000 / DrainSeconds);
                _rate = Math.Min(_rate, _knee) * (1 - drain);
                State = Phase.Backing;
            }
            else if (queue > TargetMs / 2)
            {
                State = Phase.Holding;
            }
            else
            {
                // around the last knee a quarter step; well past it the line has obviously more room again
                var careful = _knee > 0 && _rate > _knee * 0.85 && _rate < _knee * 1.1;
                _rate += step * (careful ? 0.25 : 1) * (1 - queue / (TargetMs / 2));
                State = Phase.Rising;
            }

            // no wind-up: never far above what actually got through (servers or the cap may be the limit)
            _rate = Math.Min(_rate, achieved * 1.25 + step * 4);
            _rate = Math.Clamp(_rate, MinRate, upper);
            return Rate;
        }
    }

    private void Cut(DateTimeOffset now)
    {
        if (now - _lastCut < CutEvery) return;
        _lastCut = now;
        _rate = Math.Max(MinRate, _rate * 0.5);
    }
}
