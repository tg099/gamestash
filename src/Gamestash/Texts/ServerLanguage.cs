using Gamestash.Data;
using Gamestash.Users;

namespace Gamestash.Texts;

/// <summary>
/// The language the server writes in (notifications, Home Assistant names): what an admin chose, else
/// GAMESTASH_LANGUAGE, else the first admin's UI language if set to one, else the container's time zone
/// (German-speaking zones: German, others English). Read on every use, so a change applies to the next
/// notice at once.
/// </summary>
public sealed class ServerLanguage(Settings settings, UserStore users, IConfiguration env, TimeProvider? time = null)
{
    // zones whose people read German; the admin setting or GAMESTASH_LANGUAGE covers everyone else
    private static readonly HashSet<string> GermanZones = new(StringComparer.OrdinalIgnoreCase)
    {
        "Europe/Berlin", "Europe/Vienna", "Europe/Zurich", "Europe/Busingen", "Europe/Vaduz", "Europe/Luxembourg",
    };

    public const string Key = "server.language";
    public static readonly string[] All = ["de", "en"];

    /// <summary>Raised after an admin changed it (Home Assistant announces its entities again).</summary>
    public event Action? Changed;

    public string Current => Valid(settings.Get<string>(Key)) ?? Default;

    /// <summary>Whether an admin chose it, or it still follows the default.</summary>
    public bool Chosen => Valid(settings.Get<string>(Key)) is not null;

    public string Default
    {
        get
        {
            if (Valid(env["GAMESTASH_LANGUAGE"]?.Trim().ToLowerInvariant()) is { } fromEnv) return fromEnv;
            var first = users.List().Where(u => u.IsAdmin).MinBy(u => u.Id);
            if (Valid(first?.Lang) is { } fromAdmin) return fromAdmin;
            // "system" or no admin yet: an existing German install must not switch to English silently
            var zone = env["TZ"] is { Length: > 0 } tz ? tz.Trim() : LocalZone(time ?? TimeProvider.System);
            return GermanZones.Contains(zone) ? "de" : "en";
        }
    }

    /// <summary>
    /// The system's zone name. .NET may name it by an alias with the same rules (Europe/Berlin shows up as
    /// Atlantic/Jan_Mayen), so the link /etc/localtime points to is asked first.
    /// </summary>
    public static string ZoneName(TimeProvider time) =>
        time.LocalTimeZone.Equals(TimeZoneInfo.Local) && Environment.GetEnvironmentVariable("TZ") is { Length: > 0 } tz ? tz.Trim() : LocalZone(time);

    private static string LocalZone(TimeProvider time)
    {
        var zone = time.LocalTimeZone;
        if (!zone.Equals(TimeZoneInfo.Local)) return zone.Id;
        try
        {
            var target = new FileInfo("/etc/localtime").LinkTarget;
            var at = target?.IndexOf("zoneinfo/", StringComparison.Ordinal) ?? -1;
            if (at >= 0) return target![(at + "zoneinfo/".Length)..];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // no link: the name .NET found
        }
        return zone.Id;
    }

    public ServerTexts Texts => ServerTexts.For(Current);

    /// <param name="lang">"de", "en", or null to follow the default again</param>
    public void Set(string? lang)
    {
        if (lang is not null && Valid(lang) is null) throw new ArgumentException("unknown language", nameof(lang));
        var before = Current;
        if (lang is null) settings.Set<string?>(Key, null);
        else settings.Set(Key, lang);
        if (Current != before) Changed?.Invoke();
    }

    private static string? Valid(string? lang) => lang is not null && All.Contains(lang) ? lang : null;
}
