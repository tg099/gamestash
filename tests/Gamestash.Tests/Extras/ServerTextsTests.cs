using System.Text.Json;
using Gamestash.Extras.HomeAssistant;
using Gamestash.Notify;
using Gamestash.Texts;
using Gamestash.Users;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests.Extras;

public sealed class ServerTextsTests : IDisposable
{
    private readonly TempData _data = new();

    public void Dispose() => _data.Dispose();

    private ServerLanguage Language(string? env = null, string? tz = "UTC", string localZone = "UTC") => new(_data.Settings, new UserStore(_data.Db, TimeProvider.System),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["GAMESTASH_LANGUAGE"] = env, ["TZ"] = tz }).Build(),
        new ZoneTime(TimeZoneInfo.FindSystemTimeZoneById(localZone)));

    private sealed class ZoneTime(TimeZoneInfo zone) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => zone;
    }

    [Fact]
    public void German_texts_keep_their_wording_and_decimal_comma()
    {
        var de = ServerTexts.German;
        Assert.Equal(new ServerText("Der Cache ist voll",
                "Gamestash hat 12,3 GB Spieldaten gelöscht, die am längsten nicht gebraucht wurden, um Platz für Neues zu schaffen. Belegt sind 1880 von 1900 GB."),
            de.CacheFull(12_300_000_000, 1_880_000_000_000, 1_900_000_000_000));
        Assert.Equal(new ServerText("Update im Cache: Dota 2", "Dota 2 liegt jetzt im Cache (4,2 GB) und lädt in voller LAN-Geschwindigkeit."),
            de.JobDone("Dota 2", true, 4_200_000_000, 0));
        Assert.Equal("Dota 2 liegt im Cache (500 MB), 3 Dateien hat der Server nicht geliefert.", de.JobDone("Dota 2", false, 500_000_000, 3).Message);
        Assert.Equal("1,50 TB in 12.345 Dateien übernommen, ohne etwas neu zu laden. 7 Dateien waren nicht verwendbar.",
            de.ImportFinished(1_500_000_000_000, 12_345, 7).Message);
        Assert.Equal("Alex möchte Elden Ring im Cache haben (60,5 GB).", de.GameRequested("Alex", "Elden Ring", 60_500_000_000).Message);
    }

    [Fact]
    public void English_texts_use_english_numbers()
    {
        var en = ServerTexts.English;
        Assert.Equal("The cache is full", en.CacheFull(1, 2, 3).Title);
        Assert.Contains("deleted 12.3 GB", en.CacheFull(12_300_000_000, 1_880_000_000_000, 1_900_000_000_000).Message);
        Assert.Equal(new ServerText("Update cached: Dota 2", "Dota 2 is in the cache now (4.2 GB) and downloads at full LAN speed."),
            en.JobDone("Dota 2", true, 4_200_000_000, 0));
        Assert.Equal("Imported 1.50 TB in 12,345 files without downloading anything again. 7 files couldn't be used.",
            en.ImportFinished(1_500_000_000_000, 12_345, 7).Message);
        Assert.Equal("Gamestash 1.5.0 is available", en.NewVersion("1.5.0", "1.4.0").Title);
        Assert.Equal("Download failed: Dota 2", en.JobFailed("Dota 2", 10).Title);
        Assert.NotEqual(ServerTexts.German.RebuiltChunksRejected(), en.RebuiltChunksRejected());
        Assert.NotEqual(ServerTexts.German.Test(), en.Test());
    }

    [Fact]
    public void Every_home_assistant_entity_has_a_name_in_both_languages()
    {
        foreach (var e in HaDiscovery.Entities)
        {
            var de = ServerTexts.German.HaName(e.Id);
            var en = ServerTexts.English.HaName(e.Id);
            Assert.NotEqual(e.Id, de);
            Assert.NotEqual(e.Id, en);
            var config = JsonDocument.Parse(HaDiscovery.Config(e, "1", "x", ServerTexts.English)).RootElement;
            Assert.Equal(en, config.GetProperty("name").GetString());
            Assert.Equal("Game cache", config.GetProperty("device").GetProperty("model").GetString());
        }
        Assert.Equal("Spielmodus", ServerTexts.German.HaName("game_mode"));
        Assert.Equal("Game mode", ServerTexts.English.HaName("game_mode"));
    }

    [Fact]
    public void Language_comes_from_the_admin_then_the_environment_then_the_first_admin()
    {
        Assert.Equal("en", Language().Current);
        var users = new UserStore(_data.Db, TimeProvider.System);
        var first = users.CreateFirstAdmin("alex", "Alex", "x");
        Assert.Equal("en", Language().Current); // "system": the time zone decides, UTC means English
        Assert.Equal("de", Language(tz: "Europe/Vienna").Current);
        users.UpdatePrefs(first.Id, null, "de");
        Assert.Equal("de", Language().Current);
        Assert.Equal("en", Language(env: "en").Current);
        Assert.Equal("de", Language(env: "fr").Current); // unknown: ignored

        var l = Language(env: "de");
        var changes = 0;
        l.Changed += () => changes++;
        l.Set("en");
        Assert.Equal(("en", true, 1), (l.Current, l.Chosen, changes));
        l.Set("en");
        Assert.Equal(1, changes);
        l.Set(null);
        Assert.Equal(("de", false, 2), (l.Current, l.Chosen, changes));
        Assert.Throws<ArgumentException>(() => l.Set("fr"));
    }

    [Theory]
    [InlineData("Europe/Berlin", "de")]
    [InlineData("Europe/Zurich", "de")]
    [InlineData("Europe/Luxembourg", "de")]
    [InlineData("Europe/Paris", "en")]
    [InlineData("America/New_York", "en")]
    public void Without_an_admin_choice_the_time_zone_decides(string zone, string expected)
    {
        // from TZ, or from the system's zone when TZ isn't set
        Assert.Equal(expected, Language(tz: zone).Current);
        Assert.Equal(expected, Language(tz: null, localZone: zone).Current);
        // a German zone doesn't override what the first admin chose explicitly, nor the environment
        Assert.Equal("en", Language(env: "en", tz: "Europe/Berlin").Current);
    }

    [Fact]
    public void An_explicit_admin_language_beats_the_time_zone()
    {
        var users = new UserStore(_data.Db, TimeProvider.System);
        var first = users.CreateFirstAdmin("alex", "Alex", "x");
        users.UpdatePrefs(first.Id, null, "en");
        Assert.Equal("en", Language(tz: "Europe/Berlin").Current);
    }

    [Fact]
    public async Task Home_assistant_announces_its_names_again_when_the_language_changes()
    {
        var language = Language(env: "de");
        using var bridge = new HaBridge(_data.Settings, new FakeReadings(), new RecordingSignals(), () => new FakeMqtt(),
            _data.Config, TimeProvider.System, NullLogger<HaBridge>.Instance, language);
        var s = new HaSettings(true, "mqtt.local");
        var mqtt = new FakeMqtt { IsConnected = true };
        await bridge.TickAsync(mqtt, s, default);
        string NameOf(string topic) => JsonDocument.Parse(mqtt.Last()[topic]).RootElement.GetProperty("name").GetString()!;
        const string topic = "homeassistant/switch/gamestash/game_mode/config";
        Assert.Equal("Spielmodus", NameOf(topic));

        while (mqtt.Published.TryDequeue(out _)) { }
        await bridge.TickAsync(mqtt, s, default);
        Assert.Empty(mqtt.Published);

        language.Set("en");
        await bridge.TickAsync(mqtt, s, default);
        Assert.Equal("Game mode", NameOf(topic));
    }
}

public sealed class ServerLanguageApiTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task Admins_choose_the_language_and_notices_follow_it()
    {
        var c = _app.Browser();
        await (await c.Post("/api/auth/setup", new { username = "alex", display_name = "Alex", password = "geheim123", setup_code = TestSetup.Code })).Json();
        var l = await (await c.GetAsync("/api/admin/language")).Json();
        // the default depends on the machine's time zone here
        var fallback = l.GetProperty("default").GetString();
        Assert.Equal(fallback, l.GetProperty("current").GetString());
        Assert.False(l.GetProperty("chosen").GetBoolean());

        l = await (await c.Put("/api/admin/language", new { language = "de" })).Json();
        Assert.Equal("de", l.GetProperty("current").GetString());
        Assert.True(l.GetProperty("chosen").GetBoolean());
        var notifier = _app.Services.GetRequiredService<Gamestash.Extras.Notify.Notifier>();
        Assert.Equal("de", notifier.Texts.Lang);

        Assert.Equal("input_invalid", await (await c.Put("/api/admin/language", new { language = "fr" })).Error(System.Net.HttpStatusCode.BadRequest));
        l = await (await c.Put("/api/admin/language", new { language = (string?)null })).Json();
        Assert.False(l.GetProperty("chosen").GetBoolean());
        Assert.Equal(fallback, notifier.Texts.Lang);

        // the worded overload goes through the same notifier
        _app.Services.GetRequiredService<INotifier>().Notify(NoticeKind.Problem, t => t.JobFailed("x", 1));
    }
}
