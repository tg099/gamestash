using System.Globalization;

namespace Gamestash.Prefill;

/// <summary>How fast prefill may load during a stretch of time.</summary>
public static class Modes
{
    public const string Off = "off";
    public const string Limited = "limited";
    public const string Full = "full";

    public static bool Valid(string? mode) => mode is Off or Limited or Full;
}

/// <summary>The kinds of download a time window can be limited to.</summary>
public static class Kinds
{
    /// <summary>A new version of a game that is in the cache already.</summary>
    public const string Update = "update";
    /// <summary>Everything else: installs, purchases, requests, preloads, loads started by hand.</summary>
    public const string New = "new";

    public static string Of(string reason) => reason == "update" ? Update : New;

    public static bool Valid(string? kind) => kind is Update or New;
}

/// <summary>
/// A stretch of the week in local wall-clock time, e.g. every night 01:00–08:00 at full speed.
/// <see cref="Days"/>: 1 = Monday … 7 = Sunday, the days the window starts on. An end at or before the
/// start runs over midnight into the next day; start = end is a whole day from that time on.
/// <paramref name="Kinds"/> and <paramref name="Services"/> limit the window to some downloads
/// ("only updates", "only Battle.net"); null: all.
/// </summary>
public sealed record TimeWindow(int[] Days, string Start, string End, string Mode, double? Mbit, string[]? Kinds = null, string[]? Services = null)
{
    public bool AppliesTo(string? kind, string? service) =>
        (Kinds is null || kind is not null && Kinds.Contains(kind)) && (Services is null || service is not null && Services.Contains(service));
}

/// <summary>What applies at one moment: off, limited to a rate, or full speed.</summary>
public readonly record struct Rule(string Mode, double? Mbit)
{
    public static readonly Rule Off = new(Modes.Off, null);
    public static readonly Rule Full = new(Modes.Full, null);

    /// <summary>The cap in bytes per second; null without one (full speed or off).</summary>
    public double? CapBytesPerSecond => Mode == Modes.Limited && Mbit is { } m ? m * 125_000 : null;

    /// <summary>Lower is stricter: off, then limited (lower cap first), then full.</summary>
    internal double Strictness => Mode switch { Modes.Off => 0, Modes.Limited => 1 + (Mbit ?? 0) / 1e6, _ => 2 };
}

/// <summary>One stretch of time with one rule, in UTC.</summary>
public sealed record Segment(DateTimeOffset Start, DateTimeOffset End, Rule Rule);

/// <summary>
/// The weekly plan: windows, and what applies outside of them. Where windows overlap the stricter one
/// wins, so a "no downloads on Friday evening" window always holds. Times are local wall-clock times
/// of the server's time zone (TZ in the container), so they stay right across daylight saving changes.
/// </summary>
public sealed class WeekSchedule
{
    private readonly (bool[] Days, int Start, int End, Rule Rule)[] _windows;
    private readonly Rule _outside;

    /// <param name="kind">the kind of download the plan is for (<see cref="Kinds"/>); windows limited to other kinds don't count</param>
    /// <param name="service">the platform the plan is for; windows limited to other platforms don't count</param>
    public WeekSchedule(IEnumerable<TimeWindow> windows, string outside, double? outsideMbit, string? kind = null, string? service = null)
    {
        _windows = windows.Where(w => w.AppliesTo(kind, service)).Select(w =>
        {
            var days = new bool[8];
            foreach (var d in w.Days) days[d] = true;
            return (days, Minutes(w.Start), Minutes(w.End), new Rule(w.Mode, w.Mode == Modes.Limited ? w.Mbit : null));
        }).ToArray();
        _outside = new Rule(outside, outside == Modes.Limited ? outsideMbit : null);
    }

    public static WeekSchedule Of(PrefillSettings s, string? kind = null, string? service = null) => new(s.Windows, s.Outside, s.OutsideMbit, kind, service);

    /// <summary>"HH:mm" as minutes after midnight; throws for anything else (use <see cref="TryMinutes"/> to check).</summary>
    public static int Minutes(string hhmm) => TryMinutes(hhmm, out var m) ? m : throw new FormatException(hhmm);

    public static bool TryMinutes(string? hhmm, out int minutes)
    {
        minutes = 0;
        if (hhmm is null || !TimeOnly.TryParseExact(hhmm, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return false;
        minutes = t.Hour * 60 + t.Minute;
        return true;
    }

    /// <summary>ISO day of the week: Monday 1 … Sunday 7.</summary>
    private static int IsoDay(DayOfWeek d) => d == DayOfWeek.Sunday ? 7 : (int)d;

    /// <summary>The rule at a local wall-clock time.</summary>
    public Rule At(DateTime local)
    {
        var day = IsoDay(local.DayOfWeek);
        var yesterday = day == 1 ? 7 : day - 1;
        var m = local.Hour * 60 + local.Minute;
        Rule? best = null;
        foreach (var (days, start, end, rule) in _windows)
        {
            var inside = start < end
                ? days[day] && m >= start && m < end
                // over midnight (or a whole day): from the start today, or until the end on the day after a start day
                : (days[day] && m >= start) || (days[yesterday] && m < end);
            if (inside && (best is null || rule.Strictness < best.Value.Strictness)) best = rule;
        }
        return best ?? _outside;
    }

    public Rule At(DateTimeOffset instant, TimeZoneInfo zone) => At(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    /// <summary>
    /// The plan from <paramref name="from"/> for <paramref name="horizon"/>, as stretches with one rule each.
    /// Walks minute by minute in UTC: every boundary is a whole local minute, and daylight saving changes
    /// (a missing or a doubled hour) come out right without special cases.
    /// </summary>
    public List<Segment> Segments(DateTimeOffset from, TimeSpan horizon, TimeZoneInfo zone)
    {
        var list = new List<Segment>();
        var end = from + horizon;
        var start = from.ToUniversalTime();
        var current = At(start, zone);
        var t = new DateTimeOffset(start.Ticks - start.Ticks % TimeSpan.TicksPerMinute, TimeSpan.Zero).AddMinutes(1);
        for (; t < end; t = t.AddMinutes(1))
        {
            var rule = At(t, zone);
            if (rule == current) continue;
            list.Add(new Segment(start, t, current));
            start = t;
            current = rule;
        }
        list.Add(new Segment(start, end, current));
        return list;
    }

    /// <summary>
    /// When <paramref name="bytes"/> are done, loading at <paramref name="rateOf"/> bytes per second in each
    /// stretch (0 = nothing, null = unknown). Null if unknown or not within the plan.
    /// </summary>
    public static DateTimeOffset? Finish(long bytes, IReadOnlyList<Segment> segments, Func<Rule, double?> rateOf)
    {
        if (bytes <= 0) return segments.Count > 0 ? segments[0].Start : null;
        double left = bytes;
        foreach (var s in segments)
        {
            var rate = rateOf(s.Rule);
            if (rate is null) return null;
            if (rate <= 0) continue;
            var capacity = rate.Value * (s.End - s.Start).TotalSeconds;
            if (left <= capacity) return s.Start + TimeSpan.FromSeconds(left / rate.Value);
            left -= capacity;
        }
        return null;
    }

    /// <summary>The next moment after <paramref name="from"/> when loading is allowed again (null: never within the horizon).</summary>
    public static DateTimeOffset? NextOpen(IReadOnlyList<Segment> segments) =>
        segments.FirstOrDefault(s => s.Rule.Mode != Modes.Off)?.Start;
}
