namespace Gamestash.Prefill;

/// <summary>Why a download sits where it is, in words for the queue: "Gestern gespielt", "Oft dienstags gespielt".</summary>
/// <param name="Kind">recent, weekday, often, rare</param>
/// <param name="Days">recent/rare: days since it was last played; often: on how many days in four weeks</param>
/// <param name="Weekday">weekday: 1 = Monday … 7 = Sunday</param>
public sealed record PlayHint(string Kind, int? Days = null, int? Weekday = null);

/// <summary>How likely a game is played on a given day (0…1), and the reason worth showing.</summary>
public sealed record Chance(double Score, PlayHint? Hint);

/// <summary>
/// Sorts the queue so that what will probably be played today comes first. Each game gets a chance from
/// its play days: how recently (half of it, fading over about a week), on how many days in the last four
/// weeks, and whether it is usually played on this weekday. Requests and new games get a floor, because
/// someone wants to play them soon; downloads started by hand always come first.
///
/// What doesn't move: the download that is running (it finishes first), paused ones, and those someone
/// dragged to a place. Everything else is sorted into the remaining places. Equal chances keep their
/// current order, so the queue doesn't shuffle while nothing changes.
/// </summary>
public sealed class QueueOrder(PrefillStore store, PlayLog plays, PrefillSettingsStore settings, TimeProvider time, ILogger<QueueOrder> log)
{
    private const int History = 60;
    private readonly Lock _lock = new();

    /// <summary>
    /// The day the queue is sorted for: the evening ahead. Two hours ahead, so a download running at
    /// 2 a.m. is sorted for the evening of that day and one at 11 p.m. for the next.
    /// </summary>
    public int Target => plays.DayOf(time.GetUtcNow() + TimeSpan.FromHours(2));

    /// <summary>Play days older than the history kept go.</summary>
    public void Prune() => plays.Prune();

    /// <summary>Sorts the open downloads if smart order is on. True if the order changed.</summary>
    public bool Apply()
    {
        if (!settings.Current.SmartOrder) return false;
        lock (_lock)
        {
            var open = store.Open();
            if (open.Count < 2) return false;
            var chances = Chances(open);
            var order = Sort(open, j => chances[j.Id].Score);
            if (order.SequenceEqual(open.Select(j => j.Id))) return false;
            store.Reorder(order);
            log.LogInformation("Queue sorted by play habits");
            return true;
        }
    }

    /// <summary>The order: fixed downloads keep their places, the others fill the rest by chance.</summary>
    public static List<long> Sort(IReadOnlyList<JobRow> open, Func<JobRow, double> score)
    {
        static bool Fixed(JobRow j) => j.Placed || j.State is JobStates.Running or JobStates.Paused;
        var free = open
            .Where(j => !Fixed(j))
            .OrderBy(j => j.Reason == "manual" ? 0 : 1)
            .ThenByDescending(score)
            .ThenByDescending(j => j.Priority)
            .ThenBy(j => j.Id)
            .GetEnumerator();
        var order = new List<long>(open.Count);
        foreach (var j in open)
        {
            if (Fixed(j)) order.Add(j.Id);
            else if (free.MoveNext()) order.Add(free.Current.Id);
        }
        return order;
    }

    /// <summary>Each open download's chance, for sorting and for the hint in the queue.</summary>
    public Dictionary<long, Chance> Chances(IReadOnlyList<JobRow> open)
    {
        var target = Target;
        var today = plays.Today;
        var days = plays.Since(Math.Min(target, today) - History);
        return open.ToDictionary(j => j.Id, j =>
            Of(j.Reason, days.GetValueOrDefault((j.Service, j.GameId)) ?? [], target, today));
    }

    /// <summary>
    /// The chance of a game being played on <paramref name="target"/>, from the days it was played.
    /// <paramref name="today"/> is the calendar day now (for "played yesterday"); the target may be tomorrow.
    /// </summary>
    public static Chance Of(string reason, IReadOnlyCollection<int> days, int target, int today)
    {
        var past = days.Where(d => d <= target).ToList();
        int? last = past.Count > 0 ? past.Max() : null;
        var since = last is { } l ? Math.Max(0, target - l) : (int?)null;

        var recency = since is { } s ? Math.Exp(-s / 7.0) : 0;
        var month = past.Count(d => d > target - 28 && d < target);
        var often = Math.Min(1, month / 8.0);
        var weekday = past.Count(d => target - d is >= 7 and <= 56 && (target - d) % 7 == 0);
        var habit = Math.Min(1, weekday / 4.0);
        var score = 0.5 * recency + 0.25 * often + 0.25 * habit;

        var ago = last is { } t ? Math.Max(0, today - t) : (int?)null;
        var dow = (int)DateOnly.FromDayNumber(target).DayOfWeek;
        PlayHint? hint = ago switch
        {
            null => null,
            <= 1 => new PlayHint("recent", ago),
            _ when weekday >= 3 => new PlayHint("weekday", Weekday: dow == 0 ? 7 : dow),
            <= 13 => new PlayHint("recent", ago),
            _ when month >= 4 => new PlayHint("often", month),
            _ => new PlayHint("rare", ago),
        };

        // someone asked for it or just got it: they want to play it soon, whatever the history says
        var floor = reason switch
        {
            "request" => 0.75,
            "install" => 0.6,
            "purchase" or "preload" => 0.5,
            _ => 0,
        };
        return new Chance(Math.Max(score, floor), hint);
    }
}
