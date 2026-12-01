using System.Collections.Concurrent;

namespace Gamestash.Auth;

/// <summary>
/// Slows down password guessing: after 10 failed sign-ins from one address within 15 minutes, that address
/// has to wait until the window has passed. A successful sign-in clears the count. Accounts are counted too
/// (with a higher limit), because the address can be spoofed through X-Forwarded-For from inside the LAN.
/// </summary>
public sealed class LoginThrottle(TimeProvider time)
{
    private const int MaxFailures = 10;

    /// <summary>Failures per account from all addresses together before that account is held back.</summary>
    public const int MaxAccountFailures = 50;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset Since)> _failures = new();

    public bool Blocked(string key, int max = MaxFailures) =>
        _failures.TryGetValue(key, out var f) && f.Count >= max && time.GetUtcNow() - f.Since < Window;

    public void Failed(string key)
    {
        var now = time.GetUtcNow();
        _failures.AddOrUpdate(key, _ => (1, now), (_, f) => now - f.Since >= Window ? (1, now) : (f.Count + 1, f.Since));
        if (_failures.Count > 10_000) Prune(now);
    }

    public void Succeeded(string key) => _failures.TryRemove(key, out _);

    private void Prune(DateTimeOffset now)
    {
        foreach (var (k, f) in _failures)
            if (now - f.Since >= Window) _failures.TryRemove(k, out _);
    }
}
