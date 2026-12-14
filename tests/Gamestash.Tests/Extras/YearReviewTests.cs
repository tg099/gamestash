using System.Text.Json;
using Dapper;
using Gamestash.Data;
using Gamestash.Extras.Review;
using Gamestash.Games;
using Microsoft.Extensions.DependencyInjection;
using static Gamestash.Extras.Review.YearReview;

namespace Gamestash.Tests.Extras;

public sealed class YearReviewTests
{
    private sealed class Catalog : IGameCatalog
    {
        public GameInfo? ForGroup(string service, string group) => (service, group) switch
        {
            ("steam", "731" or "732") => new GameInfo("steam", "730", "Counter-Strike 2", null),
            ("steam", "1091501") => new GameInfo("steam", "1091500", "Cyberpunk 2077", "https://img/1091500.jpg"),
            _ => null,
        };

        public IReadOnlyList<string> GroupsOf(string service, string gameId) => [];
    }

    private static readonly DayRow[] Rows =
    [
        new("2025-12-31", "steam", 99_000_000_000, 1),
        new("2026-03-01", "steam", 10_000_000_000, 2_000_000_000),
        new("2026-03-02", "steam", 30_000_000_000, 0),
        new("2026-03-02", "epicgames", 5_000_000_000, 8_000_000_000),
        new("2026-03-03", "blizzard", 1_000_000_000, 500_000_000),
        new("2026-07-10", "steam", 2_000_000_000, 60_000_000_000),
        new("2026-07-11", "wsus", 0, 0),
    ];

    private static readonly GroupRow[] Groups =
    [
        new("steam", "731", 20_000_000_000),
        new("steam", "732", 5_000_000_000),
        new("steam", "1091501", 70_000_000_000),
        new("epicgames", "download.epicgames.com", 9_000_000_000),
    ];

    [Fact]
    public void Totals_days_and_months_are_counted_for_that_year_only()
    {
        var r = Build(2026, [2026, 2025], Rows, Groups, 5_000_000, new Catalog());
        Assert.True(r.HasData);
        Assert.Equal(48_000_000_000, r.Hit);
        Assert.Equal(70_500_000_000, r.Miss);
        Assert.Equal(48_000_000_000 / 5_000_000.0, r.SavedSeconds);
        Assert.Equal(new Day("2026-07-10", 2_000_000_000, 60_000_000_000), r.BiggestDay);
        Assert.Equal(new Day("2026-03-02", 35_000_000_000, 8_000_000_000), r.BestCacheDay);
        Assert.Equal(7, r.BusiestMonth!.Number);
        Assert.Equal(12, r.Months.Count);
        // the zero row doesn't count as a day with downloads
        Assert.Equal(4, r.ActiveDays);
        Assert.Equal(3, r.LongestStreak);
        Assert.Equal("2026-03-01", r.FirstDay);
        Assert.Equal(["steam", "epicgames", "blizzard"], r.Platforms.Select(p => p.Service));
        Assert.Null(r.Devices);
    }

    [Fact]
    public void Games_merge_their_depots_and_unknown_groups_stay_groups()
    {
        var r = Build(2026, [2026], Rows, Groups, 0, new Catalog());
        Assert.Equal(["Cyberpunk 2077", "Counter-Strike 2", "download.epicgames.com"], r.Games.Select(g => g.Name));
        Assert.Equal(25_000_000_000, r.Games[1].Bytes);
        Assert.True(r.Games[0].Known);
        Assert.False(r.Games[2].Known);
        Assert.Equal(104_000_000_000, r.NewBytes);
        // without a learned line speed nothing is made up
        Assert.Null(r.SavedSeconds);
    }

    [Fact]
    public void Without_a_catalog_depots_are_listed_as_they_are()
    {
        var r = Build(2026, [2026], Rows, Groups, 0, new NoGameCatalog());
        Assert.Equal(["1091501", "731", "download.epicgames.com", "732"], r.Games.Select(g => g.Name));
    }

    [Fact]
    public void Empty_year_has_no_data()
    {
        var r = Build(2024, [2026], Rows, Groups, 5_000_000, new Catalog());
        Assert.False(r.HasData);
        Assert.Null(r.BiggestDay);
        Assert.Null(r.SavedSeconds);
        Assert.Equal(0, r.LongestStreak);
    }

    [Fact]
    public void January_looks_back_at_last_year()
    {
        Assert.Equal(2025, DefaultYear(new DateTimeOffset(2026, 1, 12, 0, 0, 0, TimeSpan.Zero), [2025]));
        Assert.Equal(2026, DefaultYear(new DateTimeOffset(2026, 1, 12, 0, 0, 0, TimeSpan.Zero), []));
        Assert.Equal(2026, DefaultYear(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), [2025, 2026]));
    }

    [Fact]
    public async Task New_bytes_counts_all_objects_beyond_the_400_group_limit()
    {
        using var app = new AppFactory();
        var c = app.Browser();
        await (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();

        var db = app.Services.GetRequiredService<Db>();
        var createdAt = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        using (var conn = db.Open())
        using (var tx = conn.BeginTransaction())
        {
            for (var i = 0; i < 410; i++)
            {
                conn.Execute(
                    """
                    INSERT INTO cache_objects (ident, uri, service, host, total, stored_bytes, slice_count, created_at, last_access, grp)
                    VALUES (@ident, @uri, 'steam', 'lancache.steamcontent.com', 1000000, 1000000, 1, @at, @at, @grp)
                    """,
                    new { ident = $"steam-{i}", uri = $"/depot/{1000 + i}/chunk/1", at = createdAt, grp = $"{1000 + i}" },
                    tx);
            }
            tx.Commit();
        }

        var review = await (await c.GetAsync("/api/review?year=2026")).Json();
        Assert.Equal(410_000_000L, review.GetProperty("new_bytes").GetInt64());
    }
}
