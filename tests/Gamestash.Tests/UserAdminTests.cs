using System.Net;

namespace Gamestash.Tests;

public sealed class UserAdminTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    private async Task<(HttpClient admin, long adminId)> Admin()
    {
        var c = _app.Browser();
        var r = await (await c.Post("/api/auth/setup", new { username = "tristan", display_name = "Tristan", password = "geheim123", setup_code = TestSetup.Code })).Json();
        return (c, r.GetProperty("user").GetProperty("id").GetInt64());
    }

    private static async Task<(long id, string password)> Create(HttpClient admin, string username, bool isAdmin = false)
    {
        var r = await (await admin.Post("/api/admin/users", new { display_name = username, username, is_admin = isAdmin })).Json();
        return (r.GetProperty("id").GetInt64(), r.GetProperty("password").GetString()!);
    }

    [Fact]
    public async Task A_new_user_has_to_replace_the_start_password_first()
    {
        var (admin, _) = await Admin();
        var (_, start) = await Create(admin, "max");
        Assert.Matches("^[a-z2-9]{4}-[a-z2-9]{4}-[a-z2-9]{4}$", start);

        var max = _app.Browser();
        var login = await (await max.Post("/api/auth/login", new { username = "max", password = start })).Json();
        Assert.True(login.GetProperty("user").GetProperty("must_change_password").GetBoolean());

        // everything else waits until the start password is gone
        Assert.Equal("password_change_required", await (await max.GetAsync("/api/admin/update")).Error(HttpStatusCode.Forbidden));

        var me = await (await max.Put("/api/auth/me/password", new { current = start, @new = "maxPasswort1" })).Json();
        Assert.False(me.GetProperty("user").GetProperty("must_change_password").GetBoolean());
        Assert.Equal("forbidden", await (await max.GetAsync("/api/admin/users")).Error(HttpStatusCode.Forbidden));
    }

    [Fact]
    public async Task Usernames_are_unique_and_checked()
    {
        var (admin, _) = await Admin();
        await Create(admin, "max");
        Assert.Equal("username_taken", await (await admin.Post("/api/admin/users", new { display_name = "Max", username = "MAX" })).Error(HttpStatusCode.Conflict));
        Assert.Equal("username_invalid", await (await admin.Post("/api/admin/users", new { display_name = "Max", username = "max mustermann" })).Error(HttpStatusCode.BadRequest));
        Assert.Equal("name_invalid", await (await admin.Post("/api/admin/users", new { display_name = "  ", username = "maxi" })).Error(HttpStatusCode.BadRequest));
    }

    [Fact]
    public async Task Admins_rename_promote_reset_and_delete()
    {
        var (admin, adminId) = await Admin();
        var (id, start) = await Create(admin, "max");

        var renamed = await (await admin.Put($"/api/admin/users/{id}", new { display_name = "Max M.", username = "max.m" })).Json();
        Assert.Equal("max.m", renamed.GetProperty("username").GetString());

        var promoted = await (await admin.Put($"/api/admin/users/{id}/admin", new { is_admin = true })).Json();
        Assert.True(promoted.GetProperty("is_admin").GetBoolean());

        var max = _app.Browser();
        await (await max.Post("/api/auth/login", new { username = "max.m", password = start })).Json();
        var reset = await (await admin.Post($"/api/admin/users/{id}/password")).Json();
        Assert.NotEqual(start, reset.GetProperty("password").GetString());
        // the reset ends the sessions that person had
        Assert.Equal(HttpStatusCode.Unauthorized, (await max.Put("/api/auth/me", new { theme = "dark" })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/admin/users/{id}")).StatusCode);
        var list = await (await admin.GetAsync("/api/admin/users")).Json();
        Assert.Single(list.EnumerateArray());
        Assert.Equal(adminId, list[0].GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task Admins_cannot_remove_themselves()
    {
        var (admin, adminId) = await Admin();
        Assert.Equal("self", await (await admin.DeleteAsync($"/api/admin/users/{adminId}")).Error(HttpStatusCode.Forbidden));
        Assert.Equal("self", await (await admin.Put($"/api/admin/users/{adminId}/admin", new { is_admin = false })).Error(HttpStatusCode.Forbidden));
        Assert.Equal("self", await (await admin.Post($"/api/admin/users/{adminId}/password")).Error(HttpStatusCode.Forbidden));
        Assert.Equal("not_found", await (await admin.DeleteAsync("/api/admin/users/999")).Error(HttpStatusCode.NotFound));
    }

    [Fact]
    public async Task Unknown_api_paths_answer_json_404()
    {
        var c = _app.Browser();
        Assert.Equal("not_found", await (await c.GetAsync("/api/does-not-exist")).Error(HttpStatusCode.NotFound));
    }
}
