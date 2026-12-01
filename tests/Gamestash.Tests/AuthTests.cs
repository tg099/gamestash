using System.Net;

namespace Gamestash.Tests;

public sealed class AuthTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    private async Task<HttpClient> Admin()
    {
        var c = _app.Browser();
        await (await c.Post("/api/auth/setup", new { username = "tristan", display_name = "Tristan", password = "geheim123", setup_code = TestSetup.Code })).Json();
        return c;
    }

    [Fact]
    public async Task Health_reports_version()
    {
        var h = await (await _app.Browser().GetAsync("/api/health")).Json();
        Assert.Equal("ok", h.GetProperty("status").GetString());
        Assert.Equal("dev", h.GetProperty("version").GetString());
    }

    [Fact]
    public async Task First_start_asks_for_setup_once()
    {
        var c = _app.Browser();
        var state = await (await c.GetAsync("/api/auth/state")).Json();
        Assert.True(state.GetProperty("setup_needed").GetBoolean());

        var r = await (await c.Post("/api/auth/setup", new { username = "tristan", display_name = "Tristan", password = "geheim123", setup_code = TestSetup.Code })).Json();
        Assert.True(r.GetProperty("user").GetProperty("is_admin").GetBoolean());

        state = await (await c.GetAsync("/api/auth/state")).Json();
        Assert.False(state.GetProperty("setup_needed").GetBoolean());
        Assert.Equal("tristan", state.GetProperty("user").GetProperty("username").GetString());

        var again = _app.Browser();
        Assert.Equal("setup_done", await (await again.Post("/api/auth/setup", new { username = "eve", display_name = "Eve", password = "geheim123", setup_code = TestSetup.Code })).Error(HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Writes_without_the_csrf_header_are_refused()
    {
        var c = _app.CreateClient();
        var res = await c.Post("/api/auth/setup", new { username = "tristan", display_name = "Tristan", password = "geheim123", setup_code = TestSetup.Code });
        Assert.Equal("csrf", await res.Error(HttpStatusCode.Forbidden));
    }

    [Fact]
    public async Task Login_logout_and_wrong_password()
    {
        await Admin();
        var c = _app.Browser();
        Assert.Equal("invalid_credentials", await (await c.Post("/api/auth/login", new { username = "tristan", password = "falsch" })).Error(HttpStatusCode.Unauthorized));
        Assert.Equal("invalid_credentials", await (await c.Post("/api/auth/login", new { username = "niemand", password = "geheim123" })).Error(HttpStatusCode.Unauthorized));

        await (await c.Post("/api/auth/login", new { username = "TRISTAN", password = "geheim123" })).Json();
        await (await c.GetAsync("/api/admin/users")).Json();

        Assert.Equal(HttpStatusCode.NoContent, (await c.Post("/api/auth/logout")).StatusCode);
        Assert.Equal("unauthenticated", await (await c.GetAsync("/api/admin/users")).Error(HttpStatusCode.Unauthorized));
    }

    [Fact]
    public async Task Too_many_failed_logins_are_throttled()
    {
        await Admin();
        var c = _app.Browser();
        for (var i = 0; i < 10; i++)
            await (await c.Post("/api/auth/login", new { username = "tristan", password = "falsch" })).Error(HttpStatusCode.Unauthorized);
        Assert.Equal("too_many_attempts", await (await c.Post("/api/auth/login", new { username = "tristan", password = "geheim123" })).Error(HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task Preferences_are_saved_and_validated()
    {
        var c = await Admin();
        var me = await (await c.Put("/api/auth/me", new { theme = "dark", lang = "en", display_name = "  Tris  " })).Json();
        Assert.Equal("dark", me.GetProperty("user").GetProperty("theme").GetString());
        Assert.Equal("en", me.GetProperty("user").GetProperty("lang").GetString());
        Assert.Equal("Tris", me.GetProperty("user").GetProperty("display_name").GetString());
        Assert.Equal("theme_invalid", await (await c.Put("/api/auth/me", new { theme = "pink" })).Error(HttpStatusCode.BadRequest));
    }

    [Fact]
    public async Task Accent_and_look_are_saved_and_validated()
    {
        var c = await Admin();
        var me = await (await c.Put("/api/auth/me", new { accent = "#E07A1F", look = "zelda" })).Json();
        var user = me.GetProperty("user");
        Assert.Equal("#e07a1f", user.GetProperty("accent").GetString());
        Assert.Equal("zelda", user.GetProperty("look").GetString());
        Assert.Equal("system", user.GetProperty("theme").GetString()); // untouched

        // back to the default accent; the session sees what was stored
        await (await c.Put("/api/auth/me", new { accent = "" })).Json();
        var state = (await (await c.GetAsync("/api/auth/state")).Json()).GetProperty("user");
        Assert.Equal("", state.GetProperty("accent").GetString());
        Assert.Equal("zelda", state.GetProperty("look").GetString());

        Assert.Equal("accent_invalid", await (await c.Put("/api/auth/me", new { accent = "red" })).Error(HttpStatusCode.BadRequest));
        Assert.Equal("look_invalid", await (await c.Put("/api/auth/me", new { look = "Neon City!" })).Error(HttpStatusCode.BadRequest));
        foreach (var look in new[] { "alttp", "neon", "outrun", "standard" })
            Assert.Equal(look, (await (await c.Put("/api/auth/me", new { look })).Json()).GetProperty("user").GetProperty("look").GetString());
    }

    [Fact]
    public async Task Changing_the_password_signs_out_other_devices()
    {
        var first = await Admin();
        var second = _app.Browser();
        await (await second.Post("/api/auth/login", new { username = "tristan", password = "geheim123" })).Json();

        Assert.Equal("password_wrong", await (await first.Put("/api/auth/me/password", new { current = "falsch123", @new = "neuesPasswort" })).Error(HttpStatusCode.BadRequest));
        Assert.Equal("password_short", await (await first.Put("/api/auth/me/password", new { current = "geheim123", @new = "kurz" })).Error(HttpStatusCode.BadRequest));
        await (await first.Put("/api/auth/me/password", new { current = "geheim123", @new = "neuesPasswort" })).Json();

        await (await first.GetAsync("/api/admin/users")).Json();
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/admin/users")).StatusCode);
    }
}
