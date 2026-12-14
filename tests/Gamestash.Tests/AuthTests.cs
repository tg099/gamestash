using System.Net;
using System.Net.Http.Json;
using Gamestash.Auth;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests;

public sealed class AuthTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private async Task<HttpClient> Admin()
    {
        var c = _app.Browser();
        await (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();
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

        var r = await (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();
        Assert.True(r.GetProperty("user").GetProperty("is_admin").GetBoolean());

        state = await (await c.GetAsync("/api/auth/state")).Json();
        Assert.False(state.GetProperty("setup_needed").GetBoolean());
        Assert.Equal("sam", state.GetProperty("user").GetProperty("username").GetString());

        var again = _app.Browser();
        Assert.Equal("setup_done", await (await again.Post("/api/auth/setup", new { username = "eve", display_name = "Eve", password = "geheim123", setup_code = TestSetup.Code })).Error(HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Writes_without_the_csrf_header_are_refused()
    {
        var c = _app.CreateClient();
        var res = await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code });
        Assert.Equal("csrf", await res.Error(HttpStatusCode.Forbidden));
    }

    [Fact]
    public async Task Login_logout_and_wrong_password()
    {
        await Admin();
        var c = _app.Browser();
        Assert.Equal("invalid_credentials", await (await c.Post("/api/auth/login", new { username = "sam", password = "falsch" })).Error(HttpStatusCode.Unauthorized));
        Assert.Equal("invalid_credentials", await (await c.Post("/api/auth/login", new { username = "niemand", password = "geheim123" })).Error(HttpStatusCode.Unauthorized));

        await (await c.Post("/api/auth/login", new { username = "SAM", password = "geheim123" })).Json();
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
            await (await c.Post("/api/auth/login", new { username = "sam", password = "falsch" })).Error(HttpStatusCode.Unauthorized);
        Assert.Equal("too_many_attempts", await (await c.Post("/api/auth/login", new { username = "sam", password = "geheim123" })).Error(HttpStatusCode.TooManyRequests));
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
        await (await second.Post("/api/auth/login", new { username = "sam", password = "geheim123" })).Json();

        Assert.Equal("password_wrong", await (await first.Put("/api/auth/me/password", new { current = "falsch123", @new = "neuesPasswort" })).Error(HttpStatusCode.BadRequest));
        Assert.Equal("password_short", await (await first.Put("/api/auth/me/password", new { current = "geheim123", @new = "kurz" })).Error(HttpStatusCode.BadRequest));
        await (await first.Put("/api/auth/me/password", new { current = "geheim123", @new = "neuesPasswort" })).Json();

        await (await first.GetAsync("/api/admin/users")).Json();
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/admin/users")).StatusCode);
    }

    [Fact]
    public void LoginThrottle_bounds_capacity_and_evicts_expired_and_oldest_entries()
    {
        var clock = new ManualTime(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var throttle = new LoginThrottle(clock, maxEntries: 5);

        for (var i = 1; i <= 5; i++)
            for (var n = 0; n < 10; n++)
                throttle.Failed($"10.0.0.{i}");
        Assert.Equal(5, throttle.Count);
        Assert.True(throttle.Blocked("10.0.0.1"));

        // within the window and prune interval, adding a 6th key evicts the oldest (10.0.0.1) in O(1)
        throttle.Failed("10.0.0.6");
        Assert.Equal(5, throttle.Count);
        Assert.False(throttle.Blocked("10.0.0.1"));
        Assert.True(throttle.Blocked("10.0.0.2"));

        // once entries expire and the prune interval passes, expired keys are pruned first
        clock.Advance(TimeSpan.FromMinutes(16));
        throttle.Failed("10.0.0.7");
        Assert.Equal(1, throttle.Count);

        throttle.Succeeded("10.0.0.7");
        Assert.Equal(0, throttle.Count);
    }

    [Fact]
    public async Task Login_clears_account_throttle_and_ignores_unknown_usernames()
    {
        await Admin();
        var throttle = _app.Services.GetRequiredService<LoginThrottle>();

        // 49 prior guesses against sam across other addresses leave one attempt before lockout
        for (var i = 0; i < LoginThrottle.MaxAccountFailures - 1; i++)
            throttle.Failed("account:sam");

        var c = _app.Browser();
        // unknown usernames must not allocate account: throttle entries
        Assert.Equal("invalid_credentials", await (await c.Post("/api/auth/login", new { username = "does-not-exist", password = "x" })).Error(HttpStatusCode.Unauthorized));
        Assert.False(throttle.Blocked("account:does-not-exist", 1));

        // a successful login resets both IP and account:sam counters
        await (await c.Post("/api/auth/login", new { username = "SAM", password = "geheim123" })).Json();
        Assert.False(throttle.Blocked("account:sam", 1));
        Assert.Equal("invalid_credentials", await (await c.Post("/api/auth/login", new { username = "sam", password = "wrong" })).Error(HttpStatusCode.Unauthorized));
    }

    [Fact]
    public async Task Login_invalidates_previous_session_cookie()
    {
        await Admin();
        var c = _app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = false });
        c.DefaultRequestHeaders.Add("X-Gamestash", "1");

        var firstLogin = await c.Post("/api/auth/login", new { username = "sam", password = "geheim123" });
        firstLogin.EnsureSuccessStatusCode();
        var oldCookie = firstLogin.Headers.GetValues("Set-Cookie").First(v => v.StartsWith($"{Sessions.Cookie}=", StringComparison.Ordinal)).Split(';')[0];

        // send old cookie with the second login: it must be deleted from the database
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { username = "sam", password = "geheim123" }),
        };
        req.Headers.Add("Cookie", oldCookie);
        var secondLogin = await c.SendAsync(req);
        secondLogin.EnsureSuccessStatusCode();
        var newCookie = secondLogin.Headers.GetValues("Set-Cookie").First(v => v.StartsWith($"{Sessions.Cookie}=", StringComparison.Ordinal)).Split(';')[0];

        var checkOld = new HttpRequestMessage(HttpMethod.Get, "/api/admin/users");
        checkOld.Headers.Add("Cookie", oldCookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(checkOld)).StatusCode);

        var checkNew = new HttpRequestMessage(HttpMethod.Get, "/api/admin/users");
        checkNew.Headers.Add("Cookie", newCookie);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(checkNew)).StatusCode);
    }

    [Fact]
    public async Task Live_sse_stops_after_session_revocation()
    {
        var clock = new ManualTime(DateTimeOffset.UtcNow);
        using var app = _app.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(clock)));
        var admin = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = true });
        admin.DefaultRequestHeaders.Add("X-Gamestash", "1");
        await (await admin.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();

        var created = await (await admin.Post("/api/admin/users", new { display_name = "Lena", username = "lena" })).Json();
        var lenaId = created.GetProperty("id").GetInt64();
        var startPw = created.GetProperty("password").GetString()!;

        var lena = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = true });
        lena.DefaultRequestHeaders.Add("X-Gamestash", "1");
        await (await lena.Post("/api/auth/login", new { username = "lena", password = startPw })).Json();
        await (await lena.Put("/api/auth/me/password", new { current = startPw, @new = "langesPasswort1" })).Json();

        using var res = await lena.GetAsync("/api/cache/live", HttpCompletionOption.ResponseHeadersRead);
        res.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync());

        // wait for the first SSE data frame
        string? line;
        do { line = await reader.ReadLineAsync(); } while (line is not null && !line.StartsWith("data:", StringComparison.Ordinal));
        Assert.NotNull(line);

        // delete user (revokes session) and advance time past the 30 s revalidation interval
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/admin/users/{lenaId}")).StatusCode);
        clock.Advance(TimeSpan.FromSeconds(31));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await reader.ReadLineAsync(timeout.Token) is not null) { }
    }
}
