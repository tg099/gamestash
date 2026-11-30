using System.Diagnostics;
using Gamestash.Prefill;

namespace Gamestash.Tests.Prefill;

public sealed class ThrottleTests
{
    [Fact]
    public async Task Without_a_limit_nothing_waits()
    {
        var t = new PrefillThrottle(TimeProvider.System);
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++) await t.WaitAsync(1 << 20, CancellationToken.None);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(200));
        Assert.False(t.Limiting);
        Assert.Equal(1000L << 20, t.Bytes);
    }

    [Fact]
    public async Task Readers_together_get_the_rate_and_no_more()
    {
        var t = new PrefillThrottle(TimeProvider.System) { Rate = 1_000_000 };
        var watch = Stopwatch.StartNew();
        // four readers, 2.5 MB in 64 KiB reads: 2.5 s at 1 MB/s, minus the quarter second of budget
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            for (var i = 0; i < 10; i++) await t.WaitAsync(62_500, CancellationToken.None);
        }));
        // never faster than the rate; the upper end only catches a throttle that stalls (CI machines are slow)
        Assert.InRange(watch.Elapsed.TotalSeconds, 2.0, 5.0);
        Assert.True(t.Limiting);
    }

    [Fact]
    public async Task A_raised_rate_lets_waiting_readers_go_at_once()
    {
        var t = new PrefillThrottle(TimeProvider.System) { Rate = 1000 };
        var wait = t.WaitAsync(1_000_000, CancellationToken.None).AsTask();
        await Task.Delay(200);
        Assert.False(wait.IsCompleted);
        // timed from raising the rate only: a busy CI machine may take long for the delay above
        var watch = Stopwatch.StartNew();
        t.Rate = double.PositiveInfinity;
        await wait;
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }
}
