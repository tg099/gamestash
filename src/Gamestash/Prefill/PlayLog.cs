using Dapper;
using Gamestash.Data;

namespace Gamestash.Prefill;

/// <summary>
/// On which days each game was played (in the server's time zone), for the last few months. Days are
/// stored as <see cref="DateOnly.DayNumber"/>. Steam reports the moment someone starts a game and every
/// few hours what its "last played" says; Epic reports "last played" with its library.
/// </summary>
public sealed class PlayLog(Db db, TimeProvider time) : IPlayLog
{
    /// <summary>Older days don't say anything about this week any more.</summary>
    public const int KeptDays = 120;

    /// <summary>The server's calendar day of a moment.</summary>
    public int DayOf(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, time.LocalTimeZone).DateTime).DayNumber;

    public int Today => DayOf(time.GetUtcNow());

    public void Played(string service, IEnumerable<(string GameId, DateTimeOffset At)> plays)
    {
        var today = Today;
        var rows = plays
            .Select(p => (p.GameId, Day: DayOf(p.At)))
            .Where(p => p.GameId.Length > 0 && p.Day <= today + 1 && p.Day > today - KeptDays)
            .Distinct()
            .ToList();
        if (rows.Count == 0) return;
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        foreach (var (gameId, day) in rows)
            c.Execute("INSERT OR IGNORE INTO play_days (service, game_id, day) VALUES (@service, @gameId, @day)", new { service, gameId, day }, tx);
        tx.Commit();
    }

    /// <summary>Per game (service, id): the days it was played since <paramref name="from"/>.</summary>
    public Dictionary<(string Service, string GameId), List<int>> Since(int from)
    {
        using var c = db.Open();
        return c.Query<(string Service, string GameId, long Day)>(
                "SELECT service, game_id, day FROM play_days WHERE day >= @from", new { from })
            .GroupBy(r => (r.Service, r.GameId))
            .ToDictionary(g => g.Key, g => g.Select(r => (int)r.Day).ToList());
    }

    /// <summary>Days older than <see cref="KeptDays"/> go.</summary>
    public void Prune()
    {
        using var c = db.Open();
        c.Execute("DELETE FROM play_days WHERE day < @before", new { before = Today - KeptDays });
    }
}
