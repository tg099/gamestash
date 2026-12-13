using Gamestash.Prefill;
using Gamestash.Proxy;

namespace Gamestash.Manage;

/// <summary>
/// Checks give way to the PCs: while the cache is serving downloads, the disk belongs to them. Reading
/// files for a check at the same time would slow the downloads and spoil the measurement.
/// </summary>
public class DiskGate(Traffic traffic)
{
    /// <summary>More than this per second going out to PCs counts as "someone is downloading".</summary>
    public const double BusyBytesPerSecond = 2_000_000;

    /// <summary>Only real PC sessions count: Gamestash's own prefill writes must not starve disk checks.</summary>
    public virtual bool Busy =>
        traffic.Current.Sessions
            .Where(s => !string.Equals(s.Client, PrefillEngine.Client, StringComparison.Ordinal))
            .Sum(s => s.HitSpeed + s.MissSpeed) > BusyBytesPerSecond;

    /// <summary>Waits until nobody downloads; tells the job it is waiting meanwhile.</summary>
    public async Task WaitIdleAsync(StorageJob job, CancellationToken ct)
    {
        if (!Busy) return;
        job.Waiting = true;
        try
        {
            while (Busy) await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        finally
        {
            job.Waiting = false;
        }
    }
}
