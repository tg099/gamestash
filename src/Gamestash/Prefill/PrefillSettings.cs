using Gamestash.Data;
using Gamestash.Web;

namespace Gamestash.Prefill;

/// <summary>What admins set under "Downloads aus dem Internet".</summary>
/// <param name="Windows">the weekly time windows</param>
/// <param name="Outside">what applies outside of every window</param>
/// <param name="LatencyControl">hold back as soon as the line's round-trip time rises (on by default)</param>
/// <param name="LiveFirst">pause while a PC is downloading from the internet</param>
/// <param name="SmartOrder">sort the queue by what will probably be played today (<see cref="QueueOrder"/>)</param>
/// <param name="DailyGb">at most this much from the internet per day (local calendar day); null: no limit</param>
/// <param name="Priority">downloads that skip time windows, limits and the daily limit</param>
public sealed record PrefillSettings(
    IReadOnlyList<TimeWindow> Windows,
    string Outside,
    double? OutsideMbit,
    bool LatencyControl,
    bool LiveFirst,
    bool SmartOrder = true,
    double? DailyGb = null,
    PriorityRules? Priority = null)
{
    public const int MaxWindows = 24;

    /// <summary>The priority rules, the defaults where none were saved yet.</summary>
    public PriorityRules Rules => Priority ?? new PriorityRules();

    /// <summary>Nights at full speed, daytime gently (a fifth of a 40 Mbit/s line), with latency control on top.</summary>
    public static readonly PrefillSettings Default = new(
        [new TimeWindow([1, 2, 3, 4, 5, 6, 7], "01:00", "08:00", Modes.Full, null)],
        Modes.Limited, 8, LatencyControl: true, LiveFirst: true);

    /// <summary>Checked and tidied input; throws an <see cref="ApiException"/> for what can't be used.</summary>
    public PrefillSettings Validated()
    {
        if (Windows is null || Windows.Count > MaxWindows) throw ApiException.BadRequest("prefill_window_invalid");
        var windows = new List<TimeWindow>();
        foreach (var w in Windows)
        {
            if (w is null || w.Days is null || w.Days.Length == 0 || w.Days.Any(d => d is < 1 or > 7)
                || !WeekSchedule.TryMinutes(w.Start, out _) || !WeekSchedule.TryMinutes(w.End, out _) || !Modes.Valid(w.Mode))
                throw ApiException.BadRequest("prefill_window_invalid");
            // no filter, or a non-empty one: "only updates of nothing" would be a window that never applies
            if (w.Kinds is { } k && (k.Length == 0 || k.Any(x => !Kinds.Valid(x)))) throw ApiException.BadRequest("prefill_window_invalid");
            if (w.Services is { } sv && (sv.Length == 0 || sv.Length > 16 || sv.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 32 || !x.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))))
                throw ApiException.BadRequest("prefill_window_invalid");
            windows.Add(new TimeWindow(w.Days.Distinct().Order().ToArray(), w.Start, w.End, w.Mode, w.Mode == Modes.Limited ? Mbit(w.Mbit) : null,
                w.Kinds?.Distinct().Order(StringComparer.Ordinal).ToArray(), w.Services?.Distinct().Order(StringComparer.Ordinal).ToArray()));
        }
        if (!Modes.Valid(Outside)) throw ApiException.BadRequest("prefill_window_invalid");
        if (DailyGb is { } gb && !(gb >= 1 && gb <= 100_000)) throw ApiException.BadRequest("prefill_daily_invalid");
        var rules = Rules;
        if (rules.PlayedDays is < 1 or > 60) throw ApiException.BadRequest("input_invalid");
        return new PrefillSettings(windows, Outside, Outside == Modes.Limited ? Mbit(OutsideMbit) : null, LatencyControl, LiveFirst, SmartOrder,
            DailyGb is { } d ? Math.Round(d, 1) : null, rules);
    }

    private static double Mbit(double? v) =>
        v is { } m && m >= 0.5 && m <= 10_000 ? Math.Round(m, 1) : throw ApiException.BadRequest("prefill_mbit_invalid");
}

/// <summary>
/// Downloads that don't wait: they load at once at full speed, past time windows, speed limits and the
/// daily limit. Game mode and making room for PCs still hold them back, so nobody's game suffers.
/// </summary>
/// <param name="Purchase">games just bought</param>
/// <param name="Request">requests someone in the household made (once approved)</param>
/// <param name="Manual">downloads an admin started by hand</param>
/// <param name="Preload">games preloaded before their release</param>
/// <param name="Played">updates of games played in the last <paramref name="PlayedDays"/> days</param>
public sealed record PriorityRules(
    bool Purchase = true,
    bool Request = false,
    bool Manual = false,
    bool Preload = false,
    bool Played = false,
    int PlayedDays = 3)
{
    /// <summary>Whether a download of this reason skips the plan; <paramref name="played"/> says if its game was played lately.</summary>
    public bool Skips(string reason, Func<bool> played) => reason switch
    {
        "purchase" => Purchase,
        "request" => Request,
        "manual" => Manual,
        "preload" => Preload,
        "update" => Played && played(),
        _ => false,
    };
}

/// <summary>The settings, kept in memory and in the settings table.</summary>
public sealed class PrefillSettingsStore(Settings settings)
{
    private const string Key = "prefill.settings";
    private PrefillSettings? _current;

    public PrefillSettings Current => _current ??= Load();

    public event Action? Changed;

    private const string TodayKey = "prefill.today";

    /// <summary>What prefill loaded from the internet on a day (day number of the local calendar).</summary>
    public sealed record Today(int Day, long Bytes);

    public Today LoadToday()
    {
        try
        {
            return settings.Get<Today>(TodayKey) ?? new Today(0, 0);
        }
        catch (System.Text.Json.JsonException)
        {
            return new Today(0, 0);
        }
    }

    public void SaveToday(Today value) => settings.Set(TodayKey, value);

    public void Save(PrefillSettings value)
    {
        var v = value.Validated();
        settings.Set(Key, v);
        _current = v;
        Changed?.Invoke();
    }

    private PrefillSettings Load()
    {
        try
        {
            return settings.Get<PrefillSettings>(Key)?.Validated() ?? PrefillSettings.Default;
        }
        catch (Exception e) when (e is ApiException or System.Text.Json.JsonException)
        {
            return PrefillSettings.Default;
        }
    }
}
