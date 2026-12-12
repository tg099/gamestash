using System.Net;
using System.Net.Http.Json;
using Gamestash.Prefill;

namespace Gamestash.Tests.Prefill;

public sealed class GameModeTests : IAsyncLifetime
{
    private FakeCdn _cdn = null!;
    private PrefillApp _app = null!;

    public async Task InitializeAsync()
    {
        _cdn = await FakeCdn.StartAsync();
        _app = new PrefillApp(_cdn.Port);
    }

    public async Task DisposeAsync()
    {
        _app.Dispose();
        await _cdn.DisposeAsync();
    }

    [Fact]
    public void Any_source_pauses_and_each_switches_off_only_its_own()
    {
        var gm = _app.Service<GameMode>();
        var changes = 0;
        gm.Changed += () => changes++;
        gm.Report("steam:1", true, "spielt Dota 2");
        gm.Set("key:1", "Home Assistant", true, "PC an", null);
        Assert.True(gm.Active);
        Assert.Equal(["key:1", "steam:1"], gm.Sources.Select(s => s.Id).Order());
        Assert.Equal("Steam", gm.Sources.Single(s => s.Id == "steam:1").Label);

        gm.Report("steam:1", false, null);
        Assert.True(gm.Active);
        Assert.Equal("Home Assistant", Assert.Single(gm.Sources).Label);

        // the same report again changes nothing
        var before = changes;
        gm.Set("key:1", "Home Assistant", true, "PC an", null);
        Assert.Equal(before, changes);

        gm.Clear();
        Assert.False(gm.Active);
    }

    [Fact]
    public async Task A_time_limit_ends_game_mode_by_itself()
    {
        var gm = _app.Service<GameMode>();
        gm.Set("user:1", "Sam", true, null, TimeSpan.FromSeconds(1));
        Assert.True(gm.Active);
        await Task.Delay(2100);
        Assert.False(gm.Active);
    }

    [Fact]
    public async Task People_switch_it_in_the_app_and_can_end_every_source()
    {
        var admin = await _app.Admin();
        var on = await (await admin.Post("/api/gamemode", new { active = true })).Json();
        Assert.True(on.GetProperty("active").GetBoolean());
        Assert.Equal("Sam", on.GetProperty("sources")[0].GetProperty("label").GetString());

        _app.Service<GameMode>().Report("steam:2", true, null);
        var off = await (await admin.Post("/api/gamemode", new { active = false })).Json();
        Assert.True(off.GetProperty("active").GetBoolean()); // Steam still says someone plays

        var all = await (await admin.Post("/api/gamemode", new { active = false, all = true })).Json();
        Assert.False(all.GetProperty("active").GetBoolean());

        var anonymous = _app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/gamemode")).StatusCode);
    }

    [Fact]
    public async Task Home_Assistant_uses_an_api_key_and_only_its_hash_is_stored()
    {
        var admin = await _app.Admin();
        var created = await (await admin.Post("/api/prefill/keys", new { name = "Home Assistant" })).Json();
        var key = created.GetProperty("key").GetString()!;
        Assert.StartsWith("gs_", key);

        // a plain script: no cookie, no CSRF header, just the key
        var ha = _app.CreateClient();
        ha.DefaultRequestHeaders.Add("X-Api-Key", key);
        var on = await (await ha.PostAsJsonAsync("/api/gamemode", new { active = true, reason = "PC im Arbeitszimmer an" })).Json();
        Assert.True(on.GetProperty("active").GetBoolean());
        var src = on.GetProperty("sources")[0];
        Assert.Equal("Home Assistant", src.GetProperty("label").GetString());
        Assert.Equal("PC im Arbeitszimmer an", src.GetProperty("reason").GetString());
        Assert.True((await (await ha.GetAsync("/api/gamemode")).Json()).GetProperty("active").GetBoolean());

        // the key opens nothing else
        Assert.Equal(HttpStatusCode.Unauthorized, (await ha.GetAsync("/api/prefill")).StatusCode);

        var stored = _app.Service<ApiKeys>().List().Single();
        Assert.NotNull(stored.LastUsedAt);
        using (var c = _app.Service<Gamestash.Data.Db>().Open())
            Assert.DoesNotContain(key, Dapper.SqlMapper.ExecuteScalar<string>(c, "SELECT key_hash FROM prefill_api_keys"));

        var wrong = _app.CreateClient();
        wrong.DefaultRequestHeaders.Add("X-Api-Key", "gs_wrong");
        Assert.Equal("prefill_api_key", await (await wrong.PostAsJsonAsync("/api/gamemode", new { active = true })).Error(HttpStatusCode.Unauthorized));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/prefill/keys/{stored.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ha.PostAsJsonAsync("/api/gamemode", new { active = false })).StatusCode);
    }

    [Fact]
    public async Task Settings_are_checked_and_kept()
    {
        var admin = await _app.Admin();
        var bad = new { windows = new[] { new { days = new[] { 8 }, start = "01:00", end = "08:00", mode = "full", mbit = (double?)null } }, outside = "off", outside_mbit = (double?)null, latency_control = true, live_first = true };
        Assert.Equal("prefill_window_invalid", await (await admin.Put("/api/prefill/settings", bad)).Error(HttpStatusCode.BadRequest));
        var noCap = new { windows = Array.Empty<object>(), outside = "limited", outside_mbit = (double?)null, latency_control = true, live_first = true };
        Assert.Equal("prefill_mbit_invalid", await (await admin.Put("/api/prefill/settings", noCap)).Error(HttpStatusCode.BadRequest));

        var good = new { windows = new[] { new { days = new[] { 5, 1, 1 }, start = "22:30", end = "06:00", mode = "limited", mbit = (double?)20 } }, outside = "off", outside_mbit = (double?)null, latency_control = false, live_first = true };
        var saved = await (await admin.Put("/api/prefill/settings", good)).Json();
        Assert.Equal("[1,5]", saved.GetProperty("windows")[0].GetProperty("days").GetRawText());
        Assert.False(saved.GetProperty("latency_control").GetBoolean());
        var again = await (await admin.GetAsync("/api/prefill/settings")).Json();
        Assert.Equal(20, again.GetProperty("windows")[0].GetProperty("mbit").GetDouble());
    }

    [Fact]
    public async Task Game_id_is_exposed_in_gamemode_and_prefill_and_legacy_entries_still_load()
    {
        var admin = await _app.Admin();
        var gm = _app.Service<GameMode>();
        gm.Report("steam:123", true, "Team Fortress 2", "440");
        gm.Set("user:1", "Sam", true, "Manual", null);

        foreach (var url in new[] { "/api/gamemode", "/api/prefill" })
        {
            var body = await (await admin.GetAsync(url)).Json();
            var view = url == "/api/prefill" ? body.GetProperty("game_mode") : body;
            Assert.True(view.GetProperty("active").GetBoolean());
            var sources = view.GetProperty("sources").EnumerateArray().ToList();
            var steam = sources.Single(s => s.GetProperty("id").GetString() == "steam:123");
            Assert.Equal("440", steam.GetProperty("game_id").GetString());
            Assert.Equal("Team Fortress 2", steam.GetProperty("reason").GetString());
            var manual = sources.Single(s => s.GetProperty("id").GetString() == "user:1");
            Assert.Equal(System.Text.Json.JsonValueKind.Null, manual.GetProperty("game_id").ValueKind);
        }

        // a persisted entry from before gameId existed still loads cleanly
        var settings = _app.Service<Gamestash.Data.Settings>();
        using (var c = _app.Service<Gamestash.Data.Db>().Open())
            Dapper.SqlMapper.Execute(c,
                "INSERT INTO settings (key, value) VALUES ('prefill.game_mode', @v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                new { v = """[{"id":"steam:999","label":"Steam","reason":"Old","since":1700000000,"until":null}]""" });
        var reloaded = new GameMode(settings, TimeProvider.System);
        var legacy = Assert.Single(reloaded.Sources);
        Assert.Equal("steam:999", legacy.Id);
        Assert.Null(legacy.GameId);
    }
}
