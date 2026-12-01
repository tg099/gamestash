using Gamestash.Data;
using Gamestash.Web;

namespace Gamestash.Prefill;

/// <summary>What admins set under "Downloads aus dem Internet".</summary>
/// <param name="Windows">the weekly time windows</param>
/// <param name="Outside">what applies outside of every window</param>
/// <param name="LatencyControl">hold back as soon as the line's round-trip time rises (on by default)</param>
/// <param name="LiveFirst">pause while a PC is downloading from the internet</param>
/// <param name="SmartOrder">sort the queue by what will probably be played today (<see cref="QueueOrder"/>)</param>
public sealed record PrefillSettings(
    IReadOnlyList<TimeWindow> Windows,
    string Outside,
    double? OutsideMbit,
    bool LatencyControl,
    bool LiveFirst,
    bool SmartOrder = true)
{
    public const int MaxWindows = 24;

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
            windows.Add(new TimeWindow(w.Days.Distinct().Order().ToArray(), w.Start, w.End, w.Mode, w.Mode == Modes.Limited ? Mbit(w.Mbit) : null));
        }
        if (!Modes.Valid(Outside)) throw ApiException.BadRequest("prefill_window_invalid");
        return new PrefillSettings(windows, Outside, Outside == Modes.Limited ? Mbit(OutsideMbit) : null, LatencyControl, LiveFirst, SmartOrder);
    }

    private static double Mbit(double? v) =>
        v is { } m && m >= 0.5 && m <= 10_000 ? Math.Round(m, 1) : throw ApiException.BadRequest("prefill_mbit_invalid");
}

/// <summary>The settings, kept in memory and in the settings table.</summary>
public sealed class PrefillSettingsStore(Settings settings)
{
    private const string Key = "prefill.settings";
    private PrefillSettings? _current;

    public PrefillSettings Current => _current ??= Load();

    public event Action? Changed;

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
