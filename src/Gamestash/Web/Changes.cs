namespace Gamestash.Web;

/// <summary>How often each kind of state has changed since the start; the UI reloads what moved.</summary>
public sealed record Revisions(long Games, long Storage, long Jobs);

/// <summary>
/// Tells open pages that something they show has changed, so they reload it right away instead of
/// waiting for their next poll. Only counters: cheap enough to bump on every write. The live stream
/// (/api/cache/live) sends them whenever they move.
/// </summary>
public sealed class Changes
{
    private long _games, _storage, _jobs;

    /// <summary>A game's state: followed, loaded, checked, an update waiting.</summary>
    public void Games() => Interlocked.Increment(ref _games);

    /// <summary>What is on the disk: something deleted, imported, cleaned up.</summary>
    public void Storage() => Interlocked.Increment(ref _storage);

    /// <summary>The download queue: a job added, started, paused, finished.</summary>
    public void Jobs() => Interlocked.Increment(ref _jobs);

    public Revisions Current => new(Interlocked.Read(ref _games), Interlocked.Read(ref _storage), Interlocked.Read(ref _jobs));
}
