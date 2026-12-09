using Gamestash.Notify;

namespace Gamestash.Extras.Notify;

/// <summary>
/// Decides whether a notice goes out, so a phone never buzzes every 30 seconds because the cache stays
/// full for hours: the same notice only once in a while, some kinds at most once a day, and never more
/// than a handful per hour in total.
/// </summary>
public sealed class NoticeGate
{
    /// <summary>An identical notice (kind, title, text) is dropped for this long.</summary>
    public static readonly TimeSpan Repeat = TimeSpan.FromHours(6);

    /// <summary>At most this many notices in a row, then one more every <see cref="Refill"/>.</summary>
    public const int Burst = 10;

    public static readonly TimeSpan Refill = TimeSpan.FromMinutes(6);

    /// <summary>Kinds that describe a lasting state: one notice per period, whatever the text says.</summary>
    public static readonly IReadOnlyDictionary<NoticeKind, TimeSpan> Cooldown = new Dictionary<NoticeKind, TimeSpan>
    {
        [NoticeKind.CacheFull] = TimeSpan.FromDays(1),
    };

    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _seen = [];
    private readonly Dictionary<NoticeKind, DateTimeOffset> _lastOfKind;
    private double _tokens = Burst;
    private DateTimeOffset _refilled;

    public NoticeGate(IReadOnlyDictionary<NoticeKind, DateTimeOffset>? lastOfKind = null, DateTimeOffset? now = null)
    {
        _lastOfKind = lastOfKind is null ? [] : new Dictionary<NoticeKind, DateTimeOffset>(lastOfKind);
        _refilled = now ?? DateTimeOffset.MinValue;
    }

    public enum Verdict { Send, Duplicate, Cooldown, RateLimited }

    public Verdict Admit(NoticeKind kind, string title, string message, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (Cooldown.TryGetValue(kind, out var cool) && _lastOfKind.TryGetValue(kind, out var last) && now - last < cool)
                return Verdict.Cooldown;

            var key = $"{(int)kind}\u001f{title}\u001f{message}";
            if (_seen.TryGetValue(key, out var seen) && now - seen < Repeat) return Verdict.Duplicate;

            if (_refilled == DateTimeOffset.MinValue) _refilled = now;
            if (now > _refilled)
            {
                _tokens = Math.Min(Burst, _tokens + (now - _refilled) / Refill);
                _refilled = now;
            }
            else if (now < _refilled)
            {
                // clock jumped backwards: keep current tokens and resync baseline
                _refilled = now;
            }
            if (_tokens < 1) return Verdict.RateLimited;

            _tokens -= 1;
            _seen[key] = now;
            if (Cooldown.ContainsKey(kind)) _lastOfKind[kind] = now;
            if (_seen.Count > 500)
                foreach (var (k, at) in _seen.ToArray())
                    if (now - at >= Repeat) _seen.Remove(k);
            return Verdict.Send;
        }
    }

    /// <summary>When each cooldown kind last went out, to survive a restart.</summary>
    public Dictionary<NoticeKind, DateTimeOffset> LastOfKind()
    {
        lock (_lock) return new(_lastOfKind);
    }
}
