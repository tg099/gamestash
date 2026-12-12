using System.Net;
using System.Text.Json;
using Dapper;
using Gamestash.Data;
using Gamestash.Prefill;
using Gamestash.Steam;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests.Steam;

public sealed class GameModeIgnoreTests : IDisposable
{
    private const ulong SamId = 76561198000000001;
    private const ulong LenaId = 76561198000000002;
    private readonly SteamApp _app = new(realGameMode: true);

    public void Dispose() => _app.Dispose();

    private async Task<HttpClient> Admin()
    {
        var c = _app.Browser();
        await (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();
        return c;
    }

    private async Task<HttpClient> User(HttpClient admin, string name)
    {
        var r = await (await admin.Post("/api/admin/users", new { display_name = name, username = name })).Json();
        var c = _app.Browser();
        await (await c.Post("/api/auth/login", new { username = name, password = r.GetProperty("password").GetString() })).Json();
        await (await c.Put("/api/auth/me/password", new { current = r.GetProperty("password").GetString(), @new = "langesPasswort1" })).Json();
        return c;
    }

    private static async Task<JsonElement> Until(Func<Task<JsonElement>> get, Func<JsonElement, bool> ok)
    {
        for (var i = 0; i < 400; i++)
        {
            var v = await get();
            if (ok(v)) return v;
            await Task.Delay(50);
        }
        return await get();
    }

    private async Task<long> LinkAccount(HttpClient client, ulong steamId, string accountName)
    {
        var token = FakeSteam.Token(steamId);
        _app.Steam.Licenses[token] = [new LicenseInfo(100, 0, 0, DateTimeOffset.UtcNow.AddYears(-1))];
        await (await client.Post("/api/steam/login/qr")).Json();
        _app.Steam.Qr!.Done.SetResult(new SteamLoginResult(accountName, token));
        await Until(async () => await (await client.GetAsync("/api/steam/login")).Json(), v => v.GetProperty("state").GetString() == "done");
        var list = await Until(async () => await (await client.GetAsync("/api/steam/accounts")).Json(),
            arr => arr.EnumerateArray().Any(a => a.GetProperty("steam_id").GetString() == steamId.ToString()
                && a.GetProperty("state").GetString() == "connected"
                && a.GetProperty("games").GetInt32() > 0));
        return list.EnumerateArray().Single(a => a.GetProperty("steam_id").GetString() == steamId.ToString()).GetProperty("id").GetInt64();
    }

    [Fact]
    public async Task Ignored_game_does_not_activate_game_mode_but_still_logs_last_played()
    {
        var admin = await Admin();
        await LinkAccount(admin, SamId, "sam_steam");
        var session = _app.Steam.Sessions["sam_steam"];
        var gm = _app.Get<GameMode>();
        var store = _app.Get<SteamStore>();

        // ignore TF2 (440) before playing
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsync("/api/steam/gamemode/ignored/440", null)).StatusCode);
        var beforePlayed = store.LastPlayed().GetValueOrDefault(440u);

        session.Play(440);
        Assert.False(gm.Active);
        Assert.True(store.LastPlayed().TryGetValue(440, out var afterPlayed) && afterPlayed >= beforePlayed && afterPlayed > 0);

        // /api/steam/games & /api/steam/games/440: playing=true, ignore_game_mode=true, blocking=false
        var games = (await (await admin.GetAsync("/api/steam/games")).Json()).GetProperty("games").EnumerateArray().ToList();
        var tf2 = games.Single(g => g.GetProperty("app_id").GetInt32() == 440);
        Assert.True(tf2.GetProperty("playing").GetBoolean());
        Assert.True(tf2.GetProperty("ignore_game_mode").GetBoolean());
        Assert.False(tf2.GetProperty("blocking").GetBoolean());

        var detail = (await (await admin.GetAsync("/api/steam/games/440")).Json()).GetProperty("game");
        Assert.True(detail.GetProperty("playing").GetBoolean());
        Assert.True(detail.GetProperty("ignore_game_mode").GetBoolean());
        Assert.False(detail.GetProperty("blocking").GetBoolean());

        // /api/steam/accounts: playing.ignored=true
        var acc = (await (await admin.GetAsync("/api/steam/accounts")).Json())[0];
        Assert.False(acc.GetProperty("ignore_game_mode").GetBoolean());
        var playing = acc.GetProperty("playing");
        Assert.Equal(440, playing.GetProperty("app_id").GetInt32());
        Assert.Equal("Team Fortress 2", playing.GetProperty("name").GetString());
        Assert.True(playing.GetProperty("ignored").GetBoolean());
    }

    [Fact]
    public async Task Ignored_account_does_not_activate_game_mode_for_any_game_but_still_logs_last_played()
    {
        var admin = await Admin();
        var accId = await LinkAccount(admin, SamId, "sam_steam");
        var session = _app.Steam.Sessions["sam_steam"];
        var gm = _app.Get<GameMode>();
        var store = _app.Get<SteamStore>();

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Put($"/api/steam/accounts/{accId}/gamemode", new { ignore_game_mode = true })).StatusCode);

        // CS2 (730) has no last_played from FakeSession.PlayedAsync (only 440 does)
        Assert.False(store.LastPlayed().ContainsKey(730));
        session.Play(730);
        Assert.False(gm.Active);
        Assert.True(store.LastPlayed().ContainsKey(730));

        var acc = (await (await admin.GetAsync("/api/steam/accounts")).Json())[0];
        Assert.True(acc.GetProperty("ignore_game_mode").GetBoolean());
        Assert.Equal(730, acc.GetProperty("playing").GetProperty("app_id").GetInt32());
        Assert.True(acc.GetProperty("playing").GetProperty("ignored").GetBoolean());

        var cs2 = (await (await admin.GetAsync("/api/steam/games/730")).Json()).GetProperty("game");
        Assert.True(cs2.GetProperty("playing").GetBoolean());
        Assert.False(cs2.GetProperty("ignore_game_mode").GetBoolean());
        Assert.False(cs2.GetProperty("blocking").GetBoolean());
    }

    [Fact]
    public async Task Toggling_ignored_game_or_account_updates_game_mode_immediately_while_playing()
    {
        var admin = await Admin();
        var accId = await LinkAccount(admin, SamId, "sam_steam");
        var session = _app.Steam.Sessions["sam_steam"];
        var gm = _app.Get<GameMode>();
        var changes = 0;
        gm.Changed += () => changes++;

        session.Play(440);
        Assert.True(gm.Active);
        var gmView = await (await admin.GetAsync("/api/gamemode")).Json();
        Assert.True(gmView.GetProperty("active").GetBoolean());
        var src = Assert.Single(gmView.GetProperty("sources").EnumerateArray());
        Assert.Equal($"steam:{SamId}", src.GetProperty("id").GetString());
        Assert.Equal("Team Fortress 2", src.GetProperty("reason").GetString());
        Assert.Equal("440", src.GetProperty("game_id").GetString());

        var prefillView = await (await admin.GetAsync("/api/prefill")).Json();
        Assert.Equal("440", prefillView.GetProperty("game_mode").GetProperty("sources")[0].GetProperty("game_id").GetString());

        // ignore game while running -> game mode turns OFF immediately
        var before = changes;
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsync("/api/steam/gamemode/ignored/440", null)).StatusCode);
        Assert.False(gm.Active);
        Assert.True(changes > before);

        // un-ignore game while still running -> game mode turns ON immediately
        before = changes;
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/steam/gamemode/ignored/440")).StatusCode);
        Assert.True(gm.Active);
        Assert.True(changes > before);
        Assert.Equal("440", Assert.Single(gm.Sources).GameId);

        // ignore account while running -> game mode turns OFF immediately
        before = changes;
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Put($"/api/steam/accounts/{accId}/gamemode", new { ignore_game_mode = true })).StatusCode);
        Assert.False(gm.Active);
        Assert.True(changes > before);

        // un-ignore account while still running -> game mode turns ON immediately
        before = changes;
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Put($"/api/steam/accounts/{accId}/gamemode", new { ignore_game_mode = false })).StatusCode);
        Assert.True(gm.Active);
        Assert.True(changes > before);
    }

    [Fact]
    public async Task Multi_account_same_game_blocks_only_while_non_ignored_account_plays()
    {
        var admin = await Admin();
        var lena = await User(admin, "lena");
        var samAccId = await LinkAccount(admin, SamId, "sam_steam");
        var lenaAccId = await LinkAccount(lena, LenaId, "lena_steam");
        var samSession = _app.Steam.Sessions["sam_steam"];
        var lenaSession = _app.Steam.Sessions["lena_steam"];
        var gm = _app.Get<GameMode>();

        // Sam's account is ignored (e.g. ASF), Lena's is not
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Put($"/api/steam/accounts/{samAccId}/gamemode", new { ignore_game_mode = true })).StatusCode);

        samSession.Play(440);
        Assert.False(gm.Active);
        var g = (await (await admin.GetAsync("/api/steam/games/440")).Json()).GetProperty("game");
        Assert.True(g.GetProperty("playing").GetBoolean());
        Assert.False(g.GetProperty("blocking").GetBoolean());

        // Lena also starts playing 440 -> blocks now
        lenaSession.Play(440);
        Assert.True(gm.Active);
        Assert.Equal($"steam:{LenaId}", Assert.Single(gm.Sources).Id);
        g = (await (await admin.GetAsync("/api/steam/games/440")).Json()).GetProperty("game");
        Assert.True(g.GetProperty("playing").GetBoolean());
        Assert.True(g.GetProperty("blocking").GetBoolean());

        // Lena stops playing -> stops blocking even though Sam is still playing
        lenaSession.Play(0);
        Assert.False(gm.Active);
        g = (await (await admin.GetAsync("/api/steam/games/440")).Json()).GetProperty("game");
        Assert.True(g.GetProperty("playing").GetBoolean());
        Assert.False(g.GetProperty("blocking").GetBoolean());

        // Lena starts playing again, then admin ignores app 440 globally -> stops blocking
        lenaSession.Play(440);
        Assert.True(gm.Active);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsync("/api/steam/gamemode/ignored/440", null)).StatusCode);
        Assert.False(gm.Active);
        Assert.False((await (await admin.GetAsync("/api/steam/games/440")).Json()).GetProperty("game").GetProperty("blocking").GetBoolean());

        // cleanup check: unlinking Lena while playing clears her source
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/steam/gamemode/ignored/440")).StatusCode);
        Assert.True(gm.Active);
        Assert.Equal(HttpStatusCode.NoContent, (await lena.DeleteAsync($"/api/steam/accounts/{lenaAccId}")).StatusCode);
        Assert.False(gm.Active);
    }

    [Fact]
    public async Task Non_library_app_ids_can_be_ignored_listed_and_removed()
    {
        var admin = await Admin();
        await LinkAccount(admin, SamId, "sam_steam");
        var session = _app.Steam.Sessions["sam_steam"];
        var gm = _app.Get<GameMode>();

        // 431960 (Wallpaper Engine) is not in the linked Steam library
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsync("/api/steam/gamemode/ignored/431960", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsync("/api/steam/gamemode/ignored/440", null)).StatusCode);
        // invalid app ids rejected
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsync("/api/steam/gamemode/ignored/0", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsync("/api/steam/gamemode/ignored/-5", null)).StatusCode);

        session.Play(431960);
        Assert.False(gm.Active);

        var list = await (await admin.GetAsync("/api/steam/gamemode/ignored")).Json();
        var items = list.EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        // sorted by name ?? $"App {app_id}": "App 431960" before "Team Fortress 2"
        Assert.Equal(431960, items[0].GetProperty("app_id").GetInt32());
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("name").ValueKind);
        Assert.True(items[0].GetProperty("playing").GetBoolean());

        Assert.Equal(440, items[1].GetProperty("app_id").GetInt32());
        Assert.Equal("Team Fortress 2", items[1].GetProperty("name").GetString());
        Assert.False(items[1].GetProperty("playing").GetBoolean());

        // removing 431960 immediately activates game mode with fallback name "App 431960" and game_id "431960"
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/steam/gamemode/ignored/431960")).StatusCode);
        Assert.True(gm.Active);
        var src = Assert.Single(gm.Sources);
        Assert.Equal("App 431960", src.Reason);
        Assert.Equal("431960", src.GameId);

        var after = await (await admin.GetAsync("/api/steam/gamemode/ignored")).Json();
        Assert.Equal(440, Assert.Single(after.EnumerateArray()).GetProperty("app_id").GetInt32());

        // broken JSON in settings is handled gracefully
        using (var c = _app.Get<Db>().Open())
            c.Execute("UPDATE settings SET value = '{broken' WHERE key = 'steam.game_mode_ignored'");
        Assert.Empty(_app.Get<SteamStore>().GameModeIgnored());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsync("/api/steam/gamemode/ignored/431960", null)).StatusCode);
        Assert.Equal([431960u], _app.Get<SteamStore>().GameModeIgnored().ToArray());
    }

    [Fact]
    public async Task Authorization_enforced_for_gamemode_ignore_endpoints()
    {
        var admin = await Admin();
        var lena = await User(admin, "lena");
        var max = await User(admin, "max");
        var samAccId = await LinkAccount(admin, SamId, "sam_steam");
        var lenaAccId = await LinkAccount(lena, LenaId, "lena_steam");

        // non-admin cannot read or modify global ignored games list
        Assert.Equal("forbidden", await (await lena.GetAsync("/api/steam/gamemode/ignored")).Error(HttpStatusCode.Forbidden));
        Assert.Equal("forbidden", await (await lena.PutAsync("/api/steam/gamemode/ignored/440", null)).Error(HttpStatusCode.Forbidden));
        Assert.Equal("forbidden", await (await lena.DeleteAsync("/api/steam/gamemode/ignored/440")).Error(HttpStatusCode.Forbidden));

        // owner can toggle their own account
        Assert.Equal(HttpStatusCode.NoContent, (await lena.Put($"/api/steam/accounts/{lenaAccId}/gamemode", new { ignore_game_mode = true })).StatusCode);
        Assert.True(_app.Get<SteamStore>().Account(lenaAccId)!.IgnoreGameMode);

        // admin can toggle another user's account
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Put($"/api/steam/accounts/{lenaAccId}/gamemode", new { ignore_game_mode = false })).StatusCode);
        Assert.False(_app.Get<SteamStore>().Account(lenaAccId)!.IgnoreGameMode);

        // non-owner non-admin gets 403
        Assert.Equal("forbidden", await (await max.Put($"/api/steam/accounts/{lenaAccId}/gamemode", new { ignore_game_mode = true })).Error(HttpStatusCode.Forbidden));
        Assert.Equal("forbidden", await (await lena.Put($"/api/steam/accounts/{samAccId}/gamemode", new { ignore_game_mode = true })).Error(HttpStatusCode.Forbidden));

        // unknown account gets 404
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Put("/api/steam/accounts/99999/gamemode", new { ignore_game_mode = true })).StatusCode);
    }

    [Fact]
    public async Task Duplicate_playing_session_state_callbacks_are_ignored()
    {
        var net = new SteamKitNet(_app.Get<Gamestash.Proxy.IUpstreamResolver>(), NullLoggerFactory.Instance);
        await using var session = new SteamKitSession(net, NullLogger<SteamKitSession>.Instance);
        var events = new List<uint>();
        session.PlayingChanged += events.Add;

        // initial 0 -> 0 is ignored
        Assert.False(session.OnPlayingSessionState(0));
        Assert.Empty(events);

        // starting a game fires once; repeat presence update for the same game is ignored
        Assert.True(session.OnPlayingSessionState(440));
        Assert.Equal(440u, session.PlayingApp);
        Assert.False(session.OnPlayingSessionState(440));
        Assert.Equal([440u], events);

        // switching to another game fires; duplicate ignored
        Assert.True(session.OnPlayingSessionState(730));
        Assert.False(session.OnPlayingSessionState(730));
        Assert.Equal([440u, 730u], events);

        // stopping fires; duplicate 0 ignored
        Assert.True(session.OnPlayingSessionState(0));
        Assert.Equal(0u, session.PlayingApp);
        Assert.False(session.OnPlayingSessionState(0));
        Assert.Equal([440u, 730u, 0u], events);
    }

    [Fact]
    public async Task Stale_persisted_game_mode_is_cleared_on_restart_even_if_token_is_invalid()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using (var first = new SteamApp(dataDir: dir, realGameMode: true))
            {
                var c = first.Browser();
                await (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();
                var token = FakeSteam.Token(SamId);
                first.Steam.Licenses[token] = [new LicenseInfo(100, 0, 0, DateTimeOffset.UtcNow.AddYears(-1))];
                await (await c.Post("/api/steam/login/qr")).Json();
                first.Steam.Qr!.Done.SetResult(new SteamLoginResult("sam_steam", token));
                await Until(async () => await (await c.GetAsync("/api/steam/accounts")).Json(),
                    arr => arr.GetArrayLength() == 1 && arr[0].GetProperty("state").GetString() == "connected");

                // simulate server crash mid-game: persist active steam source and mark token invalid
                first.Get<GameMode>().Report($"steam:{SamId}", true, "Team Fortress 2", "440");
                var accId = first.Get<SteamStore>().Accounts().Single().Id;
                first.Get<SteamStore>().SetTokenInvalid(accId);
                Assert.True(first.Get<GameMode>().Active);
            }

            // restart: ExecuteAsync sees TokenInvalid and clears the stale persisted source
            using (var second = new SteamApp(dataDir: dir, realGameMode: true))
            {
                _ = second.CreateClient(); // boot host
                var gm = second.Get<GameMode>();
                for (var i = 0; i < 100 && gm.Active; i++) await Task.Delay(25);
                Assert.False(gm.Active);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
