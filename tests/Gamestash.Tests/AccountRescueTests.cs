using System.Net;
using Gamestash.Auth;
using Gamestash.Users;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests;

public sealed class SetupCodeTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    [Fact]
    public void A_new_code_each_start_easy_to_type()
    {
        var empty = new ConfigurationBuilder().Build();
        var a = new SetupCode(empty);
        var b = new SetupCode(empty);
        Assert.False(a.Preset);
        Assert.NotEqual(a.Code, b.Code);
        Assert.Matches("^[A-HJKMNP-Z2-9]{4}-[A-HJKMNP-Z2-9]{4}$", a.Code);
        // dash, spaces and case don't matter
        Assert.True(a.Matches(a.Code.Replace("-", " ").ToLowerInvariant()));
        Assert.False(a.Matches(b.Code));
        Assert.False(a.Matches(null));
        Assert.False(a.Matches(""));

        var preset = new SetupCode(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["GAMESTASH_SETUP_CODE"] = " my-code " }).Build());
        Assert.True(preset.Preset);
        Assert.True(preset.Matches("MYCODE"));
    }

    [Fact]
    public async Task The_first_account_needs_the_code_and_guessing_is_limited()
    {
        var c = _app.Browser();
        Assert.Equal("setup_code_wrong", await (await c.Post("/api/auth/setup", new { username = "alex", display_name = "Alex", password = "geheim123" })).Error(HttpStatusCode.Forbidden));
        for (var i = 0; i < 9; i++)
            Assert.Equal("setup_code_wrong", await (await c.Post("/api/auth/setup", new { username = "alex", display_name = "Alex", password = "geheim123", setup_code = "WRONG" })).Error(HttpStatusCode.Forbidden));
        // ten wrong codes from this address: even the right one waits now
        Assert.Equal("too_many_attempts", await (await c.Post("/api/auth/setup", new { username = "alex", display_name = "Alex", password = "geheim123", setup_code = TestSetup.Code })).Error(HttpStatusCode.TooManyRequests));
        var state = await (await c.GetAsync("/api/auth/state")).Json();
        Assert.True(state.GetProperty("setup_needed").GetBoolean());
    }
}

public sealed class UserCliTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    private (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = UserCli.Run(args, _app.Services.GetRequiredService<GamestashConfig>(), o, e);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task Reset_password_gives_a_start_password_and_signs_out_everywhere()
    {
        var admin = _app.Browser();
        await (await admin.Post("/api/auth/setup", new { username = "alex", display_name = "Alex", password = "geheim123", setup_code = TestSetup.Code })).Json();
        Assert.True(UserCli.Handles(["reset-password", "alex"]));
        Assert.True(UserCli.Handles(["list-users"]));
        Assert.False(UserCli.Handles(["healthcheck"]));

        var list = Run("list-users");
        Assert.Equal(0, list.Code);
        Assert.Contains("alex", list.Out);
        Assert.Contains("admin", list.Out);

        var (code, output, _) = Run("reset-password", "ALEX");
        Assert.Equal(0, code);
        var password = output.Split(": ")[1].Split('\n')[0].Trim();
        Assert.Matches("^[a-z0-9]{4}-[a-z0-9]{4}-[a-z0-9]{4}$", password);

        // the old session is gone, the old password too
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/admin/users")).StatusCode);
        var c = _app.Browser();
        Assert.Equal("invalid_credentials", await (await c.Post("/api/auth/login", new { username = "alex", password = "geheim123" })).Error(HttpStatusCode.Unauthorized));
        var me = await (await c.Post("/api/auth/login", new { username = "alex", password })).Json();
        Assert.True(me.GetProperty("user").GetProperty("must_change_password").GetBoolean());
        Assert.Contains("start password pending", Run("list-users").Out);
    }

    [Fact]
    public void Unknown_names_and_wrong_usage_fail_with_a_hint()
    {
        _ = _app.Services; // starts the app: the database exists
        var unknown = Run("reset-password", "nobody");
        Assert.Equal(1, unknown.Code);
        Assert.Contains("list-users", unknown.Err);
        Assert.Equal("No accounts yet.\n", Run("list-users").Out.Replace("\r\n", "\n"));
        Assert.Equal(2, Run("reset-password", "a", "b").Code);

        var missing = new GamestashConfig(Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N")), "", 8080, "dev", "x/y", false, "", 0, 80, 443, []);
        var e = new StringWriter();
        Assert.Equal(1, UserCli.Run(["list-users"], missing, new StringWriter(), e));
        Assert.Contains("GAMESTASH_DATA_DIR", e.ToString());
        Assert.False(Directory.Exists(missing.DataDir));
    }
}
