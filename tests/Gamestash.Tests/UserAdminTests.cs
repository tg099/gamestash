using System.Net;
using System.Net.Http.Json;
using Dapper;
using Gamestash.Users;
using Microsoft.Data.Sqlite;

namespace Gamestash.Tests;

public sealed class UserAdminTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    private async Task<(HttpClient admin, long adminId)> Admin()
    {
        var c = _app.Browser();
        var r = await (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();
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

    [Fact]
    public async Task Only_admins_can_clear_all_game_modes_and_deleting_a_user_clears_theirs()
    {
        var (admin, adminId) = await Admin();
        var (maxId, startPw) = await Create(admin, "max");
        var max = _app.Browser();
        await (await max.Post("/api/auth/login", new { username = "max", password = startPw })).Json();
        await (await max.Put("/api/auth/me/password", new { current = startPw, @new = "maxPasswort1" })).Json();

        await (await admin.Post("/api/gamemode", new { active = true, reason = "Admin" })).Json();
        await (await max.Post("/api/gamemode", new { active = true, reason = "Max" })).Json();

        // non-admin user cannot clear all game modes
        Assert.Equal("forbidden", await (await max.Post("/api/gamemode", new { active = false, all = true })).Error(HttpStatusCode.Forbidden));

        // API key cannot clear all game modes either
        var keyRes = await (await admin.Post("/api/prefill/keys", new { name = "HA" })).Json();
        var apiKey = keyRes.GetProperty("key").GetString()!;
        var ha = _app.CreateClient();
        var haReq = new HttpRequestMessage(HttpMethod.Post, "/api/gamemode")
        {
            Content = JsonContent.Create(new { active = false, all = true }),
        };
        haReq.Headers.Add("X-Api-Key", apiKey);
        Assert.Equal("forbidden", await (await ha.SendAsync(haReq)).Error(HttpStatusCode.Forbidden));

        var view = await (await admin.GetAsync("/api/gamemode")).Json();
        Assert.Equal(2, view.GetProperty("sources").GetArrayLength());

        // deleting max removes user:{maxId} from game mode via PrefillUserCleanup
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/admin/users/{maxId}")).StatusCode);
        view = await (await admin.GetAsync("/api/gamemode")).Json();
        var source = Assert.Single(view.GetProperty("sources").EnumerateArray());
        Assert.Equal($"user:{adminId}", source.GetProperty("id").GetString());

        // admin can clear all game modes
        var cleared = await (await admin.Post("/api/gamemode", new { active = false, all = true })).Json();
        Assert.False(cleared.GetProperty("active").GetBoolean());
        Assert.Empty(cleared.GetProperty("sources").EnumerateArray());
    }

    [Fact]
    public void UserCli_migrates_older_database_before_reading_users()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var dbPath = Path.Combine(dir, "gamestash.db");
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                // core-001 schema without accent/look columns added in core-005
                conn.Execute(
                    """
                    CREATE TABLE schema_migrations (id TEXT PRIMARY KEY, applied_at INTEGER NOT NULL);
                    INSERT INTO schema_migrations (id, applied_at) VALUES ('core-001', 1);
                    CREATE TABLE users (
                        id                   INTEGER PRIMARY KEY,
                        username             TEXT    NOT NULL UNIQUE COLLATE NOCASE,
                        display_name         TEXT    NOT NULL,
                        password_hash        TEXT    NOT NULL,
                        is_admin             INTEGER NOT NULL DEFAULT 0,
                        must_change_password INTEGER NOT NULL DEFAULT 0,
                        theme                TEXT    NOT NULL DEFAULT 'system',
                        lang                 TEXT    NOT NULL DEFAULT 'system',
                        created_at           INTEGER NOT NULL,
                        last_seen_at         INTEGER
                    );
                    INSERT INTO users (username, display_name, password_hash, is_admin, created_at)
                    VALUES ('legacy', 'Legacy Admin', 'hash', 1, 1700000000);
                    """);
            }

            var cfg = new GamestashConfig(dir, dir, 8080, "dev", "x/y", false, "", 0, 80, 443, []);
            var output = new StringWriter();
            var error = new StringWriter();
            var code = UserCli.Run(["list-users"], cfg, output, error);

            Assert.Equal(0, code);
            Assert.Equal("", error.ToString());
            Assert.Contains("legacy", output.ToString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
