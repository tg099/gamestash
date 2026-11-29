using Gamestash.Proxy;

namespace Gamestash.Prefill;

/// <summary>
/// A token bucket shared by all prefill downloads: together they never get more than <see cref="Rate"/>
/// bytes per second. Bytes are paid after reading, so the budget may go negative; a reader then waits
/// until it is paid off. The rate may change at any time and waiting readers follow within 50 ms.
/// </summary>
public sealed class PrefillThrottle(TimeProvider time) : IByteThrottle
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(50);
    private readonly Lock _lock = new();
    private double _rate = double.PositiveInfinity;
    private double _tokens;
    private long _stamp = time.GetTimestamp();
    private long _lastWait;
    private long _bytes;

    /// <summary>Bytes per second; infinity for no limit.</summary>
    public double Rate
    {
        get => _rate;
        set
        {
            lock (_lock)
            {
                Refill();
                _rate = value > 0 ? value : 0;
                _tokens = Math.Min(_tokens, Burst);
            }
        }
    }

    // a quarter second of budget: smooth, yet a 64 KiB read never waits for nothing
    private double Burst => double.IsPositiveInfinity(_rate) ? 0 : Math.Max(_rate / 4, 64 * 1024);

    public bool Limiting => !double.IsPositiveInfinity(_rate)
        && time.GetElapsedTime(Interlocked.Read(ref _lastWait)) < TimeSpan.FromSeconds(2);

    /// <summary>All bytes paced so far: what prefill itself loaded (for its speed).</summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    public async ValueTask WaitAsync(long bytes, CancellationToken ct)
    {
        Interlocked.Add(ref _bytes, bytes);
        lock (_lock)
        {
            if (double.IsPositiveInfinity(_rate)) return;
            Refill();
            _tokens -= bytes;
            if (_tokens >= 0) return;
        }
        while (true)
        {
            Interlocked.Exchange(ref _lastWait, time.GetTimestamp());
            TimeSpan wait;
            lock (_lock)
            {
                if (double.IsPositiveInfinity(_rate)) return;
                Refill();
                if (_tokens >= 0) return;
                wait = _rate > 0 ? TimeSpan.FromSeconds(Math.Min(-_tokens / _rate, Step.TotalSeconds)) : Step;
            }
            await Task.Delay(wait < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : wait, time, ct);
        }
    }

    private void Refill()
    {
        var now = time.GetTimestamp();
        var seconds = time.GetElapsedTime(_stamp, now).TotalSeconds;
        _stamp = now;
        if (!double.IsPositiveInfinity(_rate)) _tokens = Math.Min(Burst, _tokens + seconds * _rate);
    }
}
