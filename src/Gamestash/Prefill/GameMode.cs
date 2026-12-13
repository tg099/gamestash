using Gamestash.Data;

namespace Gamestash.Prefill;

/// <summary>
/// Someone is playing: prefill pauses while any source says so. Sources are the switch in the app (per
/// person), Home Assistant through an API key, and other features through <see cref="IGameModeSignals"/>
/// (Steam's "is playing"). Each source switches only its own report off; the switch in the app can also
/// end all of them at once ("load anyway"). Kept across restarts; ephemeral live-presence sources (Steam)
/// expire shortly after a restart unless refreshed by an active session.
/// </summary>
public sealed class GameMode : IGameModeSignals, IGameModeState
{
    private const string Key = "prefill.game_mode";
    /// <summary>How long a persisted Steam presence holds after a restart before expiring if Steam doesn't reconnect.</summary>
    internal static readonly TimeSpan StartupSteamGrace = TimeSpan.FromMinutes(2);

    private readonly Settings _settings;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Source> _sources = new(StringComparer.Ordinal);

    /// <param name="Id">who reports, e.g. "user:3", "key:1", "steam:7656…"</param>
    /// <param name="Label">who that is, for people: "Alex", "Home Assistant"</param>
    /// <param name="Until">ends by itself then (unix seconds), if set</param>
    /// <param name="GameId">platform game id if known (e.g. Steam app id), so the UI can ignore it</param>
    public sealed record Source(string Id, string Label, string? Reason, long Since, long? Until, string? GameId = null);

    public GameMode(Settings settings, TimeProvider time)
    {
        _settings = settings;
        _time = time;
        try
        {
            var graceUntil = Now + (long)StartupSteamGrace.TotalSeconds;
            foreach (var s in settings.Get<Source[]>(Key) ?? [])
            {
                // ephemeral Steam presence from before a crash/restart: hold briefly while Steam reconnects,
                // then expire automatically if the account is offline, unlinked or has an invalid token
                var restored = s.Id.StartsWith("steam:", StringComparison.Ordinal) && s.Until is null
                    ? s with { Until = graceUntil }
                    : s;
                _sources[restored.Id] = restored;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // a broken entry: start without game mode
        }
    }

    /// <summary>Raised on every change, so prefill can stop at once.</summary>
    public event Action? Changed;

    private long Now => _time.GetUtcNow().ToUnixTimeSeconds();

    public bool Active => Sources.Count > 0;

    public IReadOnlyList<Source> Sources
    {
        get
        {
            List<Source> list;
            var changed = false;
            lock (_lock)
            {
                var now = Now;
                List<string>? expired = null;
                foreach (var (id, s) in _sources)
                    if (s.Until is { } u && u <= now)
                        (expired ??= []).Add(id);
                if (expired is not null)
                {
                    foreach (var id in expired) _sources.Remove(id);
                    SaveLocked();
                    changed = true;
                }
                list = _sources.Values.OrderBy(s => s.Since).ToList();
            }
            if (changed) Changed?.Invoke();
            return list;
        }
    }

    public void Report(string source, bool active, string? reason, string? gameId = null) =>
        Set(source, LabelOf(source), active, reason, null, gameId);

    public void Set(string id, string label, bool active, string? reason, TimeSpan? duration, string? gameId = null)
    {
        bool changed;
        lock (_lock)
        {
            changed = active
                ? PutLocked(id, label, reason, duration, gameId)
                : _sources.Remove(id);
            if (changed) SaveLocked();
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>Ends game mode for every source.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            if (_sources.Count == 0) return;
            _sources.Clear();
            SaveLocked();
        }
        Changed?.Invoke();
    }

    private bool PutLocked(string id, string label, string? reason, TimeSpan? duration, string? gameId)
    {
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()[..Math.Min(reason.Trim().Length, 120)];
        gameId = string.IsNullOrWhiteSpace(gameId) ? null : gameId.Trim();
        // rounded up to the whole second: a time limit never ends early, at most a moment late
        var until = duration is { } d ? (long)Math.Ceiling((_time.GetUtcNow() + d).ToUnixTimeMilliseconds() / 1000.0) : (long?)null;
        var since = _sources.TryGetValue(id, out var old) ? old.Since : Now;
        var next = new Source(id, label, reason, since, until, gameId);
        if (old == next) return false;
        _sources[id] = next;
        return true;
    }

    private void SaveLocked() => _settings.Set(Key, _sources.Values.ToArray());

    /// <summary>"steam:7656…" → "Steam": what a feature's source id says about who it is.</summary>
    private static string LabelOf(string source)
    {
        var kind = source.Split(':', 2)[0];
        return kind switch
        {
            "steam" => "Steam",
            "mqtt" or "ha" => "Home Assistant",
            _ => kind.Length > 0 ? char.ToUpperInvariant(kind[0]) + kind[1..] : source,
        };
    }
}
