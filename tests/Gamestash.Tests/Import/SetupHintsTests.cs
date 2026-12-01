using System.Net;

namespace Gamestash.Tests.Import;

public sealed class SetupHintsTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    private async Task<HttpClient> Admin()
    {
        var c = _app.Browser();
        await (await c.Post("/api/auth/setup", new { username = "tristan", display_name = "Tristan", password = "geheim123", setup_code = TestSetup.Code })).Json();
        return c;
    }

    private static string[] Hidden(System.Text.Json.JsonElement body) =>
        body.GetProperty("hidden").EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Fact]
    public async Task Hiding_the_import_step_holds_for_every_admin()
    {
        var c = await Admin();
        Assert.Empty(Hidden(await (await c.GetAsync("/api/admin/setup")).Json()));

        Assert.Equal(["import"], Hidden(await (await c.Put("/api/admin/setup", new { hidden = new[] { "import", "import" } })).Json()));

        // a second admin sees the same list
        var r = await (await c.Post("/api/admin/users", new { display_name = "Anna", username = "anna", is_admin = true })).Json();
        var anna = _app.Browser();
        var start = r.GetProperty("password").GetString()!;
        await (await anna.Post("/api/auth/login", new { username = "anna", password = start })).Json();
        await (await anna.Put("/api/auth/me/password", new { current = start, @new = "annaPasswort1" })).Json();
        Assert.Equal(["import"], Hidden(await (await anna.GetAsync("/api/admin/setup")).Json()));

        // showing it again is the same call with the step left out
        Assert.Empty(Hidden(await (await anna.Put("/api/admin/setup", new { hidden = Array.Empty<string>() })).Json()));
        Assert.Empty(Hidden(await (await c.GetAsync("/api/admin/setup")).Json()));
    }

    [Fact]
    public async Task Only_optional_steps_can_be_hidden_and_only_by_admins()
    {
        var c = await Admin();
        Assert.Equal("input_invalid", await (await c.Put("/api/admin/setup", new { hidden = new[] { "dns" } })).Error(HttpStatusCode.BadRequest));
        Assert.Equal("input_invalid", await (await c.Put("/api/admin/setup", new { })).Error(HttpStatusCode.BadRequest));

        var r = await (await c.Post("/api/admin/users", new { display_name = "Max", username = "max" })).Json();
        var max = _app.Browser();
        var start = r.GetProperty("password").GetString()!;
        await (await max.Post("/api/auth/login", new { username = "max", password = start })).Json();
        await (await max.Put("/api/auth/me/password", new { current = start, @new = "maxPasswort1" })).Json();
        Assert.Equal("forbidden", await (await max.GetAsync("/api/admin/setup")).Error(HttpStatusCode.Forbidden));
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Browser().GetAsync("/api/admin/setup")).StatusCode);
    }
}
