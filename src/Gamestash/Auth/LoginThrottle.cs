namespace Gamestash.Auth;

/// <summary>
/// Slows down password guessing: after 10 failed sign-ins from one address within 15 minutes, that address
/// has to wait until the window has passed. A successful sign-in clears the count. Accounts are counted too
/// (with a higher limit), because the address can be spoofed through X-Forwarded-For from inside the LAN.
/// </summary>
public sealed class LoginThrottle
{
    private const int MaxFailures = 10;

    /// <summary>Failures per account from all addresses together before that account is held back.</summary>
    public const int MaxAccountFailures = 50;

    internal const int DefaultMaxEntries = 10_000;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(1);

    private sealed record Entry(string Key, int Count, DateTimeOffset Since);

    private readonly TimeProvider _time;
    private readonly int _maxEntries;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new();
    private readonly LinkedList<Entry> _order = new();
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    public LoginThrottle(TimeProvider time) : this(time, DefaultMaxEntries) { }

    internal LoginThrottle(TimeProvider time, int maxEntries)
    {
        _time = time;
        _maxEntries = maxEntries;
    }

    internal int Count
    {
        get { lock (_lock) return _map.Count; }
    }

    public bool Blocked(string key, int max = MaxFailures)
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!_map.TryGetValue(key, out var node)) return false;
            var f = node.Value;
            if (now - f.Since >= Window)
            {
                _order.Remove(node);
                _map.Remove(key);
                return false;
            }
            return f.Count >= max;
        }
    }

    public void Failed(string key)
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                var f = node.Value;
                node.Value = now - f.Since >= Window
                    ? new Entry(key, 1, now)
                    : new Entry(key, f.Count + 1, f.Since);
                _order.Remove(node);
                _order.AddLast(node);
                return;
            }
            if (_map.Count >= _maxEntries) Evict(now);
            _map[key] = _order.AddLast(new Entry(key, 1, now));
        }
    }

    public void Succeeded(string key)
    {
        lock (_lock)
        {
            if (_map.Remove(key, out var node))
                _order.Remove(node);
        }
    }

    private void Evict(DateTimeOffset now)
    {
        if (now - _lastPrune >= PruneInterval)
        {
            _lastPrune = now;
            var cur = _order.First;
            while (cur is not null)
            {
                var next = cur.Next;
                if (now - cur.Value.Since >= Window)
                {
                    _order.Remove(cur);
                    _map.Remove(cur.Value.Key);
                }
                cur = next;
            }
        }
        while (_map.Count >= _maxEntries && _order.First is { } oldest)
        {
            _order.RemoveFirst();
            _map.Remove(oldest.Value.Key);
        }
    }
}
