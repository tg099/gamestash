using Gamestash.Prefill;

namespace Gamestash.Tests.Prefill;

/// <summary>The latency controller against a simulated line: a modem with a buffer in front of a 40 Mbit/s link.</summary>
public sealed class LatencyControllerTests
{
    private const double Line = 5_000_000; // 40 Mbit/s
    private const double BaseRtt = 15;

    /// <summary>
    /// One second at a time: prefill and other traffic arrive, the line drains <see cref="Line"/> bytes,
    /// the rest waits in a buffer of two seconds (bufferbloat), which is what the round-trip time shows.
    /// </summary>
    private sealed class Sim
    {
        public readonly LatencyController C = new();
        public DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        public double Queue; // bytes in the modem's buffer
        public double Other; // bytes per second someone else wants
        public double Prefill; // what prefill got through last second
        public double OtherGot;

        public double Rtt => BaseRtt + Queue / Line * 1000;

        public void Run(int seconds, Action<int>? each = null)
        {
            for (var i = 0; i < seconds; i++)
            {
                var send = C.Quiet(Now) ? 0 : C.Rate;
                var offered = send + Other;
                var through = Math.Min(Line, offered + Queue);
                // everyone gets their share of what goes through
                Prefill = offered > 0 ? through * send / offered : 0;
                OtherGot = offered > 0 ? through * Other / offered : 0;
                Queue = Math.Clamp(Queue + offered - Line, 0, 2 * Line);
                Now = Now.AddSeconds(1);
                C.Sample(Rtt, Now);
                C.Update(Now, Prefill, Line * 1.5, loading: true);
                each?.Invoke(i);
            }
        }
    }

    [Fact]
    public void It_fills_a_quiet_line_without_filling_the_buffer()
    {
        var sim = new Sim();
        sim.C.Sample(BaseRtt, sim.Now);
        sim.Run(120);
        Assert.InRange(sim.Prefill, Line * 0.8, Line);
        Assert.True(sim.C.QueueMs < LatencyController.TargetMs * 2, $"queue {sim.C.QueueMs} ms");
        Assert.Equal(BaseRtt, sim.C.BaseMs);
    }

    [Fact]
    public void It_backs_off_quickly_when_someone_else_needs_the_line_and_comes_back_after()
    {
        var sim = new Sim();
        sim.C.Sample(BaseRtt, sim.Now);
        sim.Run(120);

        // a video call or a PC download wants 3 of the 5 MB/s
        sim.Other = 3_000_000;
        var worst = 0.0;
        sim.Run(60, i =>
        {
            if (i >= 10) worst = Math.Max(worst, sim.Rtt - BaseRtt);
        });
        Assert.True(worst < 100, $"extra delay up to {worst} ms after the first ten seconds");
        Assert.True(sim.OtherGot > 2_700_000, $"the other download only got {sim.OtherGot}");
        Assert.True(sim.C.Rate < 2_500_000, $"prefill still at {sim.C.Rate}");

        // they're done: prefill takes the line again
        sim.Other = 0;
        sim.Run(60);
        Assert.True(sim.Prefill > Line * 0.7, $"prefill back at only {sim.Prefill}");
    }

    [Fact]
    public void Lost_probes_halve_the_rate()
    {
        var c = new LatencyController();
        var now = DateTimeOffset.UnixEpoch;
        c.Sample(10, now);
        for (var i = 0; i < 60; i++)
        {
            now = now.AddSeconds(1);
            c.Sample(10, now);
            c.Update(now, c.Rate, Line, loading: true);
        }
        var before = c.Rate;
        for (var i = 0; i < 3; i++)
        {
            now = now.AddSeconds(1);
            c.Sample(null, now);
            c.Update(now, c.Rate, Line, loading: true);
        }
        Assert.True(c.Rate <= before * 0.5, $"{before} → {c.Rate}");
        Assert.Equal(LatencyController.Phase.Backing, c.State);
    }

    [Fact]
    public void Every_few_minutes_it_pauses_to_see_the_quiet_line()
    {
        var sim = new Sim();
        sim.C.Sample(BaseRtt, sim.Now);
        var quiet = new List<int>();
        sim.Run(11 * 60, i =>
        {
            if (sim.C.Quiet(sim.Now)) quiet.Add(i);
        });
        // twice in eleven minutes, a few seconds each
        Assert.InRange(quiet.Count, 4, 8);
        Assert.True(quiet[0] >= 5 * 60 - 2, $"first quiet moment after {quiet[0]} s");
    }

    [Fact]
    public void The_baseline_is_the_lowest_round_trip_of_the_last_half_hour()
    {
        var c = new LatencyController();
        var now = DateTimeOffset.UnixEpoch;
        c.Sample(10, now);
        for (var m = 1; m <= 20; m++) c.Sample(30, now.AddMinutes(m));
        Assert.Equal(10, c.BaseMs);
        // the route got longer: after half an hour the old low value is forgotten
        for (var m = 21; m <= 32; m++) c.Sample(30, now.AddMinutes(m));
        Assert.Equal(30, c.BaseMs);
    }

    [Fact]
    public void While_not_loading_the_rate_waits_where_it_was()
    {
        var c = new LatencyController();
        var now = DateTimeOffset.UnixEpoch;
        c.Sample(10, now);
        var first = c.Update(now, 0, Line, loading: false);
        Assert.Equal(LatencyController.Phase.Holding, c.State);
        Assert.Equal(first, c.Update(now.AddSeconds(30), 0, Line, loading: false));
        Assert.True(first >= LatencyController.MinRate);
    }
}
