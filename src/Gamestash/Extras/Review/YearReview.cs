using System.Globalization;
using Dapper;
using Gamestash.Auth;
using Gamestash.Data;
using Gamestash.Games;
using Gamestash.Proxy;

namespace Gamestash.Extras.Review;

/// <summary>
/// The year in review: what came from the cache and what from the internet, the biggest day, platforms and
/// the games that came into the cache. Everything is counted from what Gamestash recorded; nothing estimated
/// except the saved waiting time, which uses the learned line speed like the home page does.
/// </summary>
public static class YearReview
{
    public sealed record DayRow(string Day, string Service, long Hit, long Miss);

    public sealed record GroupRow(string Service, string Group, long Bytes);

    public sealed record Day(string Date, long Hit, long Miss);

    public sealed record Month(int Number, long Hit, long Miss);

    public sealed record Platform(string Service, long Hit, long Miss);

    public sealed record Game(string Service, string? Id, string Name, bool Known, string? ImageUrl, long Bytes);

    public sealed record Result(
        int Year,
        IReadOnlyList<int> Years,
        bool HasData,
        long Hit,
        long Miss,
        double LineSpeed,
        double? SavedSeconds,
        Day? BiggestDay,
        Day? BestCacheDay,
        Month? BusiestMonth,
        IReadOnlyList<Month> Months,
        int ActiveDays,
        int LongestStreak,
        string? FirstDay,
        IReadOnlyList<Platform> Platforms,
        IReadOnlyList<Game> Games,
        long NewBytes,
        int? Devices);

    public static Result Build(int year, IReadOnlyList<int> years, IReadOnlyList<DayRow> rows, IReadOnlyList<GroupRow> groups, double line, IGameCatalog catalog, long? newBytes = null)
    {
        var mine = rows.Where(r => r.Day.StartsWith($"{year:0000}-", StringComparison.Ordinal) && r.Hit + r.Miss > 0).ToArray();
        var hit = mine.Sum(r => r.Hit);
        var miss = mine.Sum(r => r.Miss);

        var days = mine.GroupBy(r => r.Day)
            .Select(g => new Day(g.Key, g.Sum(r => r.Hit), g.Sum(r => r.Miss)))
            .OrderBy(d => d.Date, StringComparer.Ordinal)
            .ToArray();
        var biggest = days.OrderByDescending(d => d.Hit + d.Miss).ThenBy(d => d.Date, StringComparer.Ordinal).FirstOrDefault();
        var bestCache = days.Where(d => d.Hit > 0).OrderByDescending(d => d.Hit).ThenBy(d => d.Date, StringComparer.Ordinal).FirstOrDefault();

        var months = Enumerable.Range(1, 12)
            .Select(m => new Month(m,
                days.Where(d => MonthOf(d.Date) == m).Sum(d => d.Hit),
                days.Where(d => MonthOf(d.Date) == m).Sum(d => d.Miss)))
            .ToArray();
        var busiest = months.Where(m => m.Hit + m.Miss > 0).OrderByDescending(m => m.Hit + m.Miss).ThenBy(m => m.Number).FirstOrDefault();

        var streak = 0;
        var best = 0;
        DateOnly? prev = null;
        foreach (var d in days)
        {
            var date = DateOnly.ParseExact(d.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            streak = prev is { } p && p.AddDays(1) == date ? streak + 1 : 1;
            best = Math.Max(best, streak);
            prev = date;
        }

        var platforms = mine.GroupBy(r => r.Service)
            .Select(g => new Platform(g.Key, g.Sum(r => r.Hit), g.Sum(r => r.Miss)))
            .OrderByDescending(p => p.Hit + p.Miss)
            .ThenBy(p => p.Service, StringComparer.Ordinal)
            .ToArray();

        // cache groups become games where the catalog knows them (Steam depots → app); the rest stay groups
        var games = groups
            .Select(g => (Row: g, Info: catalog.ForGroup(g.Service, g.Group)))
            .GroupBy(x => x.Info is { } i ? $"{i.Service}\u001f{i.Id}" : $"{x.Row.Service}\u001f#{x.Row.Group}")
            .Select(g =>
            {
                var first = g.First();
                return first.Info is { } i
                    ? new Game(i.Service, i.Id, i.Name, true, i.ImageUrl, g.Sum(x => x.Row.Bytes))
                    : new Game(first.Row.Service, null, first.Row.Group, false, null, g.Sum(x => x.Row.Bytes));
            })
            .OrderByDescending(g => g.Bytes)
            .ThenBy(g => g.Name, StringComparer.Ordinal)
            .Take(6)
            .ToArray();

        return new Result(
            year,
            years,
            hit + miss > 0,
            hit,
            miss,
            line,
            line > 0 && hit > 0 ? hit / line : null,
            biggest,
            bestCache,
            busiest,
            months,
            days.Length,
            best,
            days.FirstOrDefault()?.Date,
            platforms,
            games,
            newBytes ?? groups.Sum(g => g.Bytes),
            // clients aren't recorded beyond the live view, so the number of PCs isn't known
            null);
    }

    private static int MonthOf(string day) => int.Parse(day.AsSpan(5, 2), CultureInfo.InvariantCulture);

    /// <summary>The year a review is about by default: the last one in January, else this one.</summary>
    public static int DefaultYear(DateTimeOffset localNow, IReadOnlyList<int> years) =>
        localNow.Month == 1 && years.Contains(localNow.Year - 1) ? localNow.Year - 1 : localNow.Year;

    public static void MapReview(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/review", (int? year, Db db, Traffic traffic, IGameCatalog catalog, TimeProvider time) =>
        {
            using var c = db.Open();
            var years = c.Query<string>("SELECT DISTINCT substr(day, 1, 4) FROM traffic_daily WHERE hit_bytes + miss_bytes > 0")
                .Select(y => int.TryParse(y, out var v) ? v : 0).Where(y => y > 2000).OrderDescending().ToArray();
            var local = time.GetLocalNow();
            var y = year is >= 2000 and <= 2999 ? year.Value : DefaultYear(local, years);
            // tuples, not records: with no rows SQLite can't tell Dapper the column types of SUM()
            var rows = c.Query<(string, string, long, long)>(
                "SELECT day, service, hit_bytes, miss_bytes FROM traffic_daily WHERE day >= @from AND day < @to",
                new { from = $"{y:0000}-01-01", to = $"{y + 1:0000}-01-01" }).Select(r => new DayRow(r.Item1, r.Item2, r.Item3, r.Item4)).ToArray();
            var zone = time.LocalTimeZone;
            var from = new DateTimeOffset(y, 1, 1, 0, 0, 0, zone.GetUtcOffset(new DateTime(y, 1, 1))).ToUnixTimeSeconds();
            var to = new DateTimeOffset(y + 1, 1, 1, 0, 0, 0, zone.GetUtcOffset(new DateTime(y + 1, 1, 1))).ToUnixTimeSeconds();
            var groups = c.Query<(string, string, long)>(
                """
                SELECT service, grp, SUM(stored_bytes) FROM cache_objects
                WHERE created_at >= @from AND created_at < @to AND stored_bytes > 0
                GROUP BY service, grp ORDER BY 3 DESC LIMIT 400
                """, new { from, to }).Select(g => new GroupRow(g.Item1, g.Item2, g.Item3)).ToArray();
            var newBytes = c.ExecuteScalar<long>(
                "SELECT COALESCE(SUM(stored_bytes), 0) FROM cache_objects WHERE created_at >= @from AND created_at < @to AND stored_bytes > 0",
                new { from, to });
            return Build(y, years, rows, groups, traffic.LineBytesPerSecond, catalog, newBytes);
        }).RequireAccount();
    }
}
