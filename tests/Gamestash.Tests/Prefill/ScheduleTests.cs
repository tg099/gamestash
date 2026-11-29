using Gamestash.Prefill;

namespace Gamestash.Tests.Prefill;

public sealed class ScheduleTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly int[] EveryDay = [1, 2, 3, 4, 5, 6, 7];

    private static WeekSchedule Nights(string outside = Modes.Off, double? mbit = null) =>
        new([new TimeWindow(EveryDay, "01:00", "08:00", Modes.Full, null)], outside, mbit);

    /// <summary>A local Berlin time as an instant.</summary>
    private static DateTimeOffset At(int y, int mo, int d, int h, int mi = 0) =>
        new(new DateTime(y, mo, d, h, mi, 0), Berlin.GetUtcOffset(new DateTime(y, mo, d, h, mi, 0)));

    [Fact]
    public void Windows_over_midnight_belong_to_the_day_they_start()
    {
        // Friday 22:00 until Saturday 02:00
        var s = new WeekSchedule([new TimeWindow([5], "22:00", "02:00", Modes.Full, null)], Modes.Off, null);
        Assert.Equal(Modes.Off, s.At(new DateTime(2026, 12, 4, 21, 59, 0)).Mode); // Friday
        Assert.Equal(Modes.Full, s.At(new DateTime(2026, 12, 4, 22, 0, 0)).Mode);
        Assert.Equal(Modes.Full, s.At(new DateTime(2026, 12, 5, 1, 59, 0)).Mode); // Saturday night
        Assert.Equal(Modes.Off, s.At(new DateTime(2026, 12, 5, 2, 0, 0)).Mode);
        Assert.Equal(Modes.Off, s.At(new DateTime(2026, 12, 4, 1, 0, 0)).Mode); // Friday early: Thursday has no window
        // Sunday's window runs into Monday
        var sunday = new WeekSchedule([new TimeWindow([7], "23:00", "01:00", Modes.Full, null)], Modes.Off, null);
        Assert.Equal(Modes.Full, sunday.At(new DateTime(2026, 11, 30, 0, 30, 0)).Mode); // Monday 00:30
    }

    [Fact]
    public void Start_equal_to_end_is_a_whole_day()
    {
        var s = new WeekSchedule([new TimeWindow([6], "00:00", "00:00", Modes.Limited, 10)], Modes.Off, null);
        Assert.Equal(Modes.Limited, s.At(new DateTime(2026, 12, 5, 0, 0, 0)).Mode);
        Assert.Equal(Modes.Limited, s.At(new DateTime(2026, 12, 5, 23, 59, 0)).Mode);
        Assert.Equal(Modes.Off, s.At(new DateTime(2026, 12, 6, 0, 0, 0)).Mode);
    }

    [Fact]
    public void Where_windows_overlap_the_stricter_one_wins()
    {
        var s = new WeekSchedule(
        [
            new TimeWindow(EveryDay, "00:00", "00:00", Modes.Full, null),
            new TimeWindow([5], "18:00", "23:00", Modes.Limited, 4),
            new TimeWindow([5], "20:00", "22:00", Modes.Off, null),
        ], Modes.Full, null);
        Assert.Equal(Modes.Full, s.At(new DateTime(2026, 12, 4, 17, 0, 0)).Mode);
        Assert.Equal(new Rule(Modes.Limited, 4), s.At(new DateTime(2026, 12, 4, 19, 0, 0)));
        Assert.Equal(Modes.Off, s.At(new DateTime(2026, 12, 4, 21, 0, 0)).Mode);
        Assert.Equal(500_000, new Rule(Modes.Limited, 4).CapBytesPerSecond);
    }

    [Fact]
    public void Segments_follow_local_time_across_the_spring_change()
    {
        // 29 March 2026: clocks go from 02:00 to 03:00, so the night 01:00–08:00 has only six hours
        var segs = Nights().Segments(At(2026, 3, 28, 12), TimeSpan.FromDays(1), Berlin);
        var night = segs.Single(s => s.Rule.Mode == Modes.Full);
        Assert.Equal(At(2026, 3, 29, 1), night.Start);
        Assert.Equal(At(2026, 3, 29, 8), night.End);
        Assert.Equal(TimeSpan.FromHours(6), night.End - night.Start);
    }

    [Fact]
    public void Segments_follow_local_time_across_the_autumn_change()
    {
        // 25 October 2026: 03:00 becomes 02:00 again, the night has eight hours
        var segs = Nights().Segments(At(2026, 10, 24, 12), TimeSpan.FromDays(1), Berlin);
        var night = segs.Single(s => s.Rule.Mode == Modes.Full);
        Assert.Equal(TimeSpan.FromHours(8), night.End - night.Start);
        Assert.Equal(new DateTimeOffset(2026, 10, 24, 23, 0, 0, TimeSpan.Zero), night.Start);
    }

    [Fact]
    public void A_window_starting_in_the_missing_hour_starts_when_the_clock_jumps()
    {
        var s = new WeekSchedule([new TimeWindow(EveryDay, "02:30", "05:00", Modes.Full, null)], Modes.Off, null);
        var night = s.Segments(At(2026, 3, 28, 12), TimeSpan.FromDays(1), Berlin).Single(x => x.Rule.Mode == Modes.Full);
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero), night.Start); // 03:00 CEST
        Assert.Equal(TimeSpan.FromHours(2), night.End - night.Start);
    }

    [Fact]
    public void The_finish_honours_the_windows()
    {
        // Monday 30 Nov 2026, 12:00; nights only; 1 MB/s
        var now = At(2026, 11, 30, 12);
        var segs = Nights().Segments(now, TimeSpan.FromDays(21), Berlin);
        double? Rate(Rule r) => r.Mode == Modes.Off ? 0 : 1_000_000;

        // one hour of loading: Tuesday 02:00
        Assert.Equal(At(2026, 12, 1, 2), WeekSchedule.Finish(3_600_000_000, segs, Rate));
        // eight hours: all of Tuesday night (7 h) and one of Wednesday's
        Assert.Equal(At(2026, 12, 2, 2), WeekSchedule.Finish(8 * 3_600_000_000L, segs, Rate));
        // nothing to do: now
        Assert.Equal(now, WeekSchedule.Finish(0, segs, Rate));
    }

    [Fact]
    public void Limited_daytime_and_full_nights_add_up()
    {
        // from 06:00: two hours full (10 MB/s), then limited (1 MB/s) until 01:00
        var now = At(2026, 11, 30, 6);
        var segs = Nights(Modes.Limited, 8).Segments(now, TimeSpan.FromDays(3), Berlin);
        double? Rate(Rule r) => r.Mode == Modes.Full ? 10_000_000 : r.CapBytesPerSecond;
        var bytes = 2 * 3600 * 10_000_000L + 3600 * 1_000_000L;
        Assert.Equal(At(2026, 11, 30, 9), WeekSchedule.Finish(bytes, segs, Rate));
    }

    [Fact]
    public void Without_any_window_there_is_no_finish()
    {
        var never = new WeekSchedule([], Modes.Off, null);
        var segs = never.Segments(At(2026, 11, 30, 12), TimeSpan.FromDays(21), Berlin);
        Assert.Single(segs);
        Assert.Null(WeekSchedule.Finish(1000, segs, r => r.Mode == Modes.Off ? 0 : 1));
        Assert.Null(WeekSchedule.NextOpen(segs));

        // always full speed, no window needed
        var always = new WeekSchedule([], Modes.Full, null);
        var now = At(2026, 11, 30, 12);
        Assert.Equal(now.AddSeconds(100), WeekSchedule.Finish(100_000_000, always.Segments(now, TimeSpan.FromDays(1), Berlin), _ => 1_000_000));
    }

    [Fact]
    public void An_unknown_line_speed_means_an_unknown_finish_unless_capped()
    {
        Assert.Null(PrefillEngine.RateOf(Rule.Full, 0, latency: true));
        Assert.Equal(1_000_000, PrefillEngine.RateOf(new Rule(Modes.Limited, 8), 0, latency: true));
        // capped, but the line is slower than the cap
        Assert.Equal(850_000, PrefillEngine.RateOf(new Rule(Modes.Limited, 80), 1_000_000, latency: true));
        Assert.Equal(950_000, PrefillEngine.RateOf(Rule.Full, 1_000_000, latency: false));
        Assert.Equal(0, PrefillEngine.RateOf(Rule.Off, 1_000_000, latency: false));
    }

    [Fact]
    public void Settings_are_checked()
    {
        var ok = new PrefillSettings([new TimeWindow([3, 1, 3], "23:00", "06:30", Modes.Limited, 12.34)], Modes.Off, 50, true, true).Validated();
        Assert.Equal([1, 3], ok.Windows[0].Days);
        Assert.Equal(12.3, ok.Windows[0].Mbit);
        Assert.Null(ok.OutsideMbit);
        Assert.Throws<Gamestash.Web.ApiException>(() => (PrefillSettings.Default with { Windows = [new TimeWindow([1], "25:00", "06:00", Modes.Full, null)] }).Validated());
        Assert.Throws<Gamestash.Web.ApiException>(() => (PrefillSettings.Default with { Windows = [new TimeWindow([], "01:00", "06:00", Modes.Full, null)] }).Validated());
        Assert.Throws<Gamestash.Web.ApiException>(() => (PrefillSettings.Default with { Outside = "fast" }).Validated());
    }
}
