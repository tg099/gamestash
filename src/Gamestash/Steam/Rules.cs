using Gamestash.Prefill;

namespace Gamestash.Steam;

public enum UpdateAction { Load, Ask, Skip }

/// <summary>Decisions that don't need Steam or the database, so they are easy to test.</summary>
public static class Rules
{
    /// <summary>A followed game has a new version: load it, ask, or leave it.</summary>
    public static UpdateAction Decide(GameSettings s, bool followed, DateTimeOffset? lastPlayed, DateTimeOffset now) =>
        !followed ? UpdateAction.Skip : s.UpdateMode switch
        {
            UpdateModes.Auto => UpdateAction.Load,
            UpdateModes.Ask => UpdateAction.Ask,
            UpdateModes.Played => lastPlayed is { } t && now - t <= TimeSpan.FromDays(Math.Max(1, s.PlayedDays)) ? UpdateAction.Load : UpdateAction.Skip,
            _ => UpdateAction.Skip,
        };

    /// <summary>
    /// Queue priority (higher first). Updates of games played in the last two weeks come before
    /// everything else, because someone will want to play them next.
    /// </summary>
    public static int Priority(PrefillReason reason, DateTimeOffset? lastPlayed, DateTimeOffset now)
    {
        var recent = lastPlayed is { } t && now - t <= TimeSpan.FromDays(14);
        var basis = reason switch
        {
            PrefillReason.Manual => 60,
            PrefillReason.Update => 50,
            PrefillReason.Preload => 40,
            PrefillReason.Request => 35,
            PrefillReason.Install or PrefillReason.Purchase => 30,
            _ => 20,
        };
        return basis + (recent ? 20 : 0);
    }

    /// <summary>
    /// May a user ask for another game? Their approved and open requests plus the new one must fit
    /// into the quota; 0 means no limit.
    /// </summary>
    public static bool FitsQuota(long quota, long used, long size) => quota <= 0 || used + size <= quota;
}
