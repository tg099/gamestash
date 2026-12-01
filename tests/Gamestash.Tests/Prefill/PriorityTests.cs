using Gamestash.Prefill;
using Gamestash.Proxy;

namespace Gamestash.Tests.Prefill;

/// <summary>Windows limited to some downloads, the daily limit, and downloads with priority.</summary>
public sealed class PriorityTests : IAsyncLifetime
{
    private const string Host = "dl.example-cdn.test";
    private static readonly int[] EveryDay = [1, 2, 3, 4, 5, 6, 7];
    private FakeCdn _cdn = null!;
    private PrefillApp _app = null!;

    public async Task InitializeAsync()
    {
        SliceFetcher.Stall = TimeSpan.FromSeconds(5);
        _cdn = await FakeCdn.StartAsync();
        _app = new PrefillApp(_cdn.Port);
        _app.Unleash();
        await _app.CacheUnknown(Host);
    }

    public async Task DisposeAsync()
    {
        _app.Dispose();
        await _cdn.DisposeAsync();
    }

    private void Settings(PrefillSettings s) => _app.Service<PrefillSettingsStore>().Save(s);

    private Task<long> Enqueue(string title, PrefillReason reason, string path, long size, string service = "other") =>
        _app.Service<IPrefillQueue>().EnqueueAsync(new PrefillJob(service, Host, title, title, reason, 0, null, [], [new PrefillItem(Host, path, size)]), CancellationToken.None);

    [Fact]
    public void Windows_can_be_limited_to_kinds_and_platforms()
    {
        // updates never by day; Battle.net never at all; everything else full speed
        var windows = new[]
        {
            new TimeWindow(EveryDay, "08:00", "22:00", Modes.Off, null, Kinds: [Kinds.Update]),
            new TimeWindow(EveryDay, "00:00", "00:00", Modes.Off, null, Services: ["blizzard"]),
        };
        var noon = new DateTime(2026, 12, 1, 12, 0, 0);
        Assert.Equal(Modes.Off, new WeekSchedule(windows, Modes.Full, null, Kinds.Update, "steam").At(noon).Mode);
        Assert.Equal(Modes.Full, new WeekSchedule(windows, Modes.Full, null, Kinds.New, "steam").At(noon).Mode);
        Assert.Equal(Modes.Off, new WeekSchedule(windows, Modes.Full, null, Kinds.New, "blizzard").At(noon).Mode);
        Assert.Equal(Modes.Full, new WeekSchedule(windows, Modes.Full, null, Kinds.Update, "steam").At(noon.AddHours(11)).Mode);
        Assert.Equal(Kinds.Update, Kinds.Of("update"));
        Assert.Equal(Kinds.New, Kinds.Of("purchase"));

        // a filter must name something
        var empty = new PrefillSettings([new TimeWindow(EveryDay, "01:00", "02:00", Modes.Off, null, Kinds: [])], Modes.Full, null, false, false);
        Assert.Throws<Gamestash.Web.ApiException>(() => empty.Validated());
    }

    [Fact]
    public async Task A_purchase_loads_although_the_plan_says_off_an_update_waits()
    {
        Settings(new PrefillSettings([], Modes.Off, null, LatencyControl: false, LiveFirst: false, Priority: new PriorityRules(Purchase: true)));
        var update = await Enqueue("Update", PrefillReason.Update, "/file/4100", 4100);
        var bought = await Enqueue("Bought", PrefillReason.Purchase, "/file/4200", 4200);
        var job = await _app.WaitFor(bought, j => j.State == JobStates.Done);
        Assert.Equal(4200, job.BytesDone);
        await Task.Delay(1500);
        Assert.False(_cdn.Requests.ContainsKey("/file/4100"));
        Assert.Equal("window", _app.Service<PrefillEngine>().Current.Reason);

        // priority switched off: the purchase would wait too
        Settings(new PrefillSettings([], Modes.Full, null, LatencyControl: false, LiveFirst: false, Priority: new PriorityRules(Purchase: false)));
        await _app.WaitFor(update, j => j.State == JobStates.Done);
    }

    [Fact]
    public async Task A_window_for_updates_only_lets_new_games_through()
    {
        Settings(new PrefillSettings([new TimeWindow(EveryDay, "00:00", "00:00", Modes.Off, null, Kinds: [Kinds.Update])], Modes.Full, null,
            LatencyControl: false, LiveFirst: false, Priority: new PriorityRules(Purchase: false)));
        var update = await Enqueue("Update", PrefillReason.Update, "/file/4300", 4300);
        var install = await Enqueue("Install", PrefillReason.Install, "/file/4400", 4400);
        await _app.WaitFor(install, j => j.State == JobStates.Done);
        await Task.Delay(1000);
        Assert.False(_cdn.Requests.ContainsKey("/file/4300"));
        Assert.Equal(JobStates.Waiting, _app.Service<PrefillStore>().Get(update)!.State);
    }

    [Fact]
    public async Task The_daily_limit_holds_prefill_until_midnight_but_not_priority()
    {
        // 2 GB loaded today already; the engine reads the count when it starts, so a restart with it
        var today = DateOnly.FromDateTime(DateTime.Now).DayNumber;
        var dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        _app.Dispose();
        _app = new PrefillApp(_cdn.Port, dir);
        _app.Service<PrefillSettingsStore>().SaveToday(new PrefillSettingsStore.Today(today, 2_000_000_000));
        _app.Dispose();
        _app = new PrefillApp(_cdn.Port, dir);
        await _app.CacheUnknown(Host);
        Settings(new PrefillSettings([], Modes.Full, null, LatencyControl: false, LiveFirst: false, DailyGb: 1, Priority: new PriorityRules(Purchase: true)));

        var install = await Enqueue("Install", PrefillReason.Install, "/file/4500", 4500);
        await Task.Delay(1500);
        var engine = _app.Service<PrefillEngine>();
        Assert.Equal("daily", engine.Current.Reason);
        Assert.True(engine.Current.Until > DateTimeOffset.UtcNow);
        Assert.False(_cdn.Requests.ContainsKey("/file/4500"));

        var bought = await Enqueue("Bought", PrefillReason.Purchase, "/file/4600", 4600);
        await _app.WaitFor(bought, j => j.State == JobStates.Done);
        Assert.Equal(JobStates.Waiting, _app.Service<PrefillStore>().Get(install)!.State);
    }

    [Fact]
    public void Priority_rules_say_which_downloads_skip_the_plan()
    {
        var r = new PriorityRules(Purchase: true, Request: false, Manual: true, Preload: false, Played: true);
        Assert.True(r.Skips("purchase", () => false));
        Assert.False(r.Skips("request", () => false));
        Assert.True(r.Skips("manual", () => false));
        Assert.True(r.Skips("update", () => true));
        Assert.False(r.Skips("update", () => false));
        Assert.False(r.Skips("install", () => true));
    }
}
