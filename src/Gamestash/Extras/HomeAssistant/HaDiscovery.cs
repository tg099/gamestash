using System.Globalization;
using System.Text.Json;

namespace Gamestash.Extras.HomeAssistant;

/// <summary>The broker and how Gamestash shows up in Home Assistant. Stored in Settings.</summary>
public sealed record HaSettings(
    bool Enabled = false,
    string Host = "",
    int Port = 1883,
    bool Tls = false,
    string? User = null,
    string? Password = null,
    string Prefix = "homeassistant")
{
    public const string Key = "extras.homeassistant";
}

/// <summary>What Gamestash reports, read every few seconds.</summary>
public sealed record HaReadings(
    long CacheUsed,
    long CacheLimit,
    long TodayHit,
    long TodayMiss,
    double SavedSeconds,
    double CacheSpeed,
    double InternetSpeed,
    double LineBytesPerSecond,
    int ActiveDownloads,
    bool UpdateAvailable,
    bool GameMode);

/// <summary>
/// MQTT discovery: one device "Gamestash" with its sensors, a binary sensor for updates and a switch for
/// game mode. Every entity has its own retained state topic under <see cref="Base"/>, so only values that
/// changed need to be sent.
/// </summary>
public static class HaDiscovery
{
    public const string Base = "gamestash";
    public const string Availability = Base + "/availability";
    public const string GameModeCommand = Base + "/game_mode/set";

    /// <summary>One entity; its name comes from <see cref="Texts.ServerTexts.HaName"/> in the instance's language.</summary>
    public sealed record Entity(string Id, string Component, string? Unit = null, string? DeviceClass = null,
        string? StateClass = null, string? Icon = null, int? Precision = null);

    public static readonly Entity[] Entities =
    [
        new("cache_used", "sensor", "GB", "data_size", "measurement", "mdi:harddisk", 1),
        new("cache_used_percent", "sensor", "%", null, "measurement", "mdi:gauge", 0),
        new("today_from_cache", "sensor", "GB", "data_size", "total_increasing", "mdi:download-network", 2),
        new("today_from_internet", "sensor", "GB", "data_size", "total_increasing", "mdi:web", 2),
        new("saved_time", "sensor", "h", "duration", "total_increasing", "mdi:timer-sand-complete", 1),
        new("speed_from_cache", "sensor", "MB/s", "data_rate", "measurement", "mdi:speedometer", 1),
        new("speed_from_internet", "sensor", "MB/s", "data_rate", "measurement", "mdi:speedometer-slow", 1),
        new("line_speed", "sensor", "Mbit/s", "data_rate", "measurement", "mdi:wan", 0),
        new("active_downloads", "sensor", null, null, "measurement", "mdi:download", 0),
        new("update_available", "binary_sensor", null, "update"),
        new("game_mode", "switch", null, null, null, "mdi:controller"),
    ];

    public static string StateTopic(string id) => $"{Base}/{id}";

    public static string ConfigTopic(string prefix, Entity e) => $"{prefix.Trim('/')}/{e.Component}/{Base}/{e.Id}/config";

    public static string Config(Entity e, string version, string source, Texts.ServerTexts? texts = null)
    {
        texts ??= Texts.ServerTexts.German;
        var p = new Dictionary<string, object?>
        {
            ["name"] = texts.HaName(e.Id),
            ["unique_id"] = $"{Base}_{e.Id}",
            ["default_entity_id"] = $"{e.Component}.{Base}_{e.Id}",
            ["state_topic"] = StateTopic(e.Id),
            ["availability_topic"] = Availability,
            ["device"] = new Dictionary<string, object>
            {
                ["identifiers"] = new[] { Base },
                ["name"] = "Gamestash",
                ["manufacturer"] = "Gamestash",
                ["model"] = texts.HaModel,
                ["sw_version"] = version,
            },
            ["origin"] = new Dictionary<string, object> { ["name"] = "Gamestash", ["sw"] = version, ["url"] = source },
        };
        if (e.Unit is not null) p["unit_of_measurement"] = e.Unit;
        if (e.DeviceClass is not null) p["device_class"] = e.DeviceClass;
        if (e.StateClass is not null) p["state_class"] = e.StateClass;
        if (e.Icon is not null) p["icon"] = e.Icon;
        if (e.Precision is not null) p["suggested_display_precision"] = e.Precision;
        if (e.Component == "switch")
        {
            p["command_topic"] = GameModeCommand;
            p["payload_on"] = "ON";
            p["payload_off"] = "OFF";
        }
        return JsonSerializer.Serialize(p);
    }

    /// <summary>Every entity's state as sent. Rounded to what is shown, so small jitter isn't a change.</summary>
    public static Dictionary<string, string> States(HaReadings r) => new()
    {
        ["cache_used"] = Num(r.CacheUsed / 1e9, 1),
        ["cache_used_percent"] = Num(r.CacheLimit > 0 ? r.CacheUsed * 100.0 / r.CacheLimit : 0, 1),
        ["today_from_cache"] = Num(r.TodayHit / 1e9, 2),
        ["today_from_internet"] = Num(r.TodayMiss / 1e9, 2),
        ["saved_time"] = Num(r.SavedSeconds / 3600, 1),
        ["speed_from_cache"] = Num(r.CacheSpeed / 1e6, 1),
        ["speed_from_internet"] = Num(r.InternetSpeed / 1e6, 1),
        ["line_speed"] = Num(r.LineBytesPerSecond * 8 / 1e6, 0),
        ["active_downloads"] = r.ActiveDownloads.ToString(CultureInfo.InvariantCulture),
        ["update_available"] = r.UpdateAvailable ? "ON" : "OFF",
        ["game_mode"] = r.GameMode ? "ON" : "OFF",
    };

    private static string Num(double v, int digits) => Math.Round(v, digits, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture);
}
