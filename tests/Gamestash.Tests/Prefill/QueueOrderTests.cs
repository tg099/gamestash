using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Gamestash.Prefill;

namespace Gamestash.Tests.Prefill;

/// <summary>Sorting the queue by what will probably be played today.</summary>
public sealed class QueueOrderTests
{
    // a Tuesday
    private static readonly int Day = new DateOnly(2026, 12, 1).DayNumber;

    [Fact]
    public void Recently_played_beats_long_ago_and_never()
    {
        var yesterday = QueueOrder.Of("update", [Day - 1], Day, Day);
        var lastMonth = QueueOrder.Of("update", [Day - 30], Day, Day);
        var never = QueueOrder.Of("update", [], Day, Day);
        Assert.True(yesterday.Score > lastMonth.Score);
        Assert.True(lastMonth.Score > never.Score);
        Assert.Equal(0, never.Score);
        Assert.Equal(new PlayHint("recent", 1), yesterday.Hint);
        Assert.Equal(new PlayHint("rare", 30), lastMonth.Hint);
        Assert.Null(never.Hint);
    }

    [Fact]
    public void A_game_played_on_this_weekday_comes_before_one_played_on_others()
    {
        // both played four times in the last weeks and last six days ago, one always on Tuesdays
        var tuesdays = QueueOrder.Of("update", [Day - 7, Day - 14, Day - 21, Day - 28], Day, Day);
        var others = QueueOrder.Of("update", [Day - 7 + 1, Day - 14 + 1, Day - 21 + 1, Day - 28 + 1], Day, Day);
        Assert.True(tuesdays.Score > others.Score);
        Assert.Equal(new PlayHint("weekday", Weekday: 2), tuesdays.Hint);
        Assert.Equal(new PlayHint("recent", 6), others.Hint);
    }

    [Fact]
    public void Played_on_many_days_counts_even_without_a_pattern()
    {
        var often = QueueOrder.Of("update", [Day - 15, Day - 16, Day - 18, Day - 19, Day - 20, Day - 22], Day, Day);
        var once = QueueOrder.Of("update", [Day - 15], Day, Day);
        Assert.True(often.Score > once.Score);
        Assert.Equal(new PlayHint("often", 6), often.Hint);
    }

    [Fact]
    public void Requests_and_new_games_get_a_floor()
    {
        Assert.Equal(0.75, QueueOrder.Of("request", [], Day, Day).Score);
        Assert.Equal(0.5, QueueOrder.Of("purchase", [], Day, Day).Score);
        Assert.Equal(0, QueueOrder.Of("update", [], Day, Day).Score);
        // played today beats the floor
        Assert.True(QueueOrder.Of("purchase", [Day], Day, Day).Score >= 0.5);
    }

    [Fact]
    public void The_hint_counts_from_today_when_the_queue_is_sorted_for_tomorrow()
    {
        // 11 p.m.: sorted for tomorrow, but a game played today was played "today"
        var c = QueueOrder.Of("update", [Day], Day + 1, Day);
        Assert.Equal(new PlayHint("recent", 0), c.Hint);
    }

    private static JobRow Row(long id, string state = JobStates.Waiting, bool placed = false, string reason = "update", int priority = 50) =>
        new() { Id = id, State = state, Placed = placed, Reason = reason, Priority = priority };

    [Fact]
    public void Running_paused_and_placed_downloads_keep_their_places()
    {
        var open = new[]
        {
            Row(1, JobStates.Running),
            Row(2),
            Row(3, placed: true),
            Row(4, JobStates.Paused),
            Row(5),
            Row(6, reason: "manual", priority: 0),
        };
        var score = new Dictionary<long, double> { [2] = 0.1, [5] = 0.9, [6] = 0 };
        // 6 was started by hand: first of the free ones; then 5 (likely played), then 2
        Assert.Equal([1, 6, 3, 4, 5, 2], QueueOrder.Sort(open, j => score.GetValueOrDefault(j.Id)));
    }

    [Fact]
    public void Equal_chances_keep_the_current_order()
    {
        var open = new[] { Row(3, priority: 9), Row(1, priority: 8), Row(2, priority: 7) };
        Assert.Equal([3, 1, 2], QueueOrder.Sort(open, _ => 0.2));
    }
}

/// <summary>The same against the real queue: play days in the database, moving by hand, back to automatic.</summary>
public sealed class QueueOrderAppTests : IAsyncLifetime
{
    private FakeCdn _cdn = null!;
    private PrefillApp _app = null!;

    public async Task InitializeAsync()
    {
        _cdn = await FakeCdn.StartAsync();
        _app = new PrefillApp(_cdn.Port);
        _app.Unleash();
        // nothing runs: the order is all that is looked at
        _app.Service<GameMode>().Set("test", "Test", true, null, null);
    }

    public async Task DisposeAsync()
    {
        _app.Dispose();
        await _cdn.DisposeAsync();
    }

    private Task<long> Enqueue(string game, PrefillReason reason = PrefillReason.Update) =>
        _app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("steam", "steam", game, $"Game {game}", reason, 50, null, [], [new PrefillItem("cdn.test", $"/depot/{game}/chunk", 1000)]),
            CancellationToken.None);

    private List<long> Order() => _app.Service<PrefillStore>().Open().Select(j => j.Id).ToList();

    [Fact]
    public async Task Games_played_recently_move_up_and_say_why()
    {
        var now = DateTimeOffset.UtcNow;
        _app.Service<IPlayLog>().Played("steam", [("20", now.AddDays(-1)), ("30", now.AddDays(-40))]);
        var never = await Enqueue("10");
        var yesterday = await Enqueue("20");
        var longAgo = await Enqueue("30");
        Assert.Equal([yesterday, longAgo, never], Order());

        var admin = await _app.Admin();
        var body = await admin.GetFromJsonAsync<JsonElement>("/api/prefill");
        Assert.True(body.GetProperty("smart_order").GetBoolean());
        var hint = body.GetProperty("jobs")[0].GetProperty("hint");
        Assert.Equal("recent", hint.GetProperty("kind").GetString());
        Assert.Equal(1, hint.GetProperty("days").GetInt32());
    }

    [Fact]
    public async Task A_download_moved_by_hand_stays_until_sorting_is_switched_back_on()
    {
        var now = DateTimeOffset.UtcNow;
        var a = await Enqueue("10");
        var b = await Enqueue("20");
        var admin = await _app.Admin();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync("/api/prefill/order", new { ids = new[] { b, a }, moved = b })).StatusCode);
        Assert.Equal([b, a], Order());

        // a is played now: still below b, which was put there by hand
        _app.Service<IPlayLog>().Played("steam", [("10", now)]);
        _app.Service<QueueOrder>().Apply();
        Assert.Equal([b, a], Order());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync("/api/prefill/order/auto", null)).StatusCode);
        Assert.Equal([a, b], Order());
        Assert.False(_app.Service<PrefillStore>().Get(b)!.Placed);
    }

    [Fact]
    public async Task Switched_off_the_order_is_the_old_one()
    {
        var settings = _app.Service<PrefillSettingsStore>();
        settings.Save(settings.Current with { SmartOrder = false });
        _app.Service<IPlayLog>().Played("steam", [("20", DateTimeOffset.UtcNow)]);
        var a = await Enqueue("10");
        var b = await Enqueue("20");
        Assert.Equal([a, b], Order());

        var admin = await _app.Admin();
        var body = await admin.GetFromJsonAsync<JsonElement>("/api/prefill");
        Assert.False(body.GetProperty("smart_order").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("jobs")[0].GetProperty("hint").ValueKind);

        // on again: sorted at once
        settings.Save(settings.Current with { SmartOrder = true });
        Assert.Equal([b, a], Order());
    }

    [Fact]
    public void Old_settings_without_the_switch_have_it_on()
    {
        var s = JsonSerializer.Deserialize<PrefillSettings>(
            """{"windows":[],"outside":"full","outsideMbit":null,"latencyControl":true,"liveFirst":true}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(s.SmartOrder);
    }
}
