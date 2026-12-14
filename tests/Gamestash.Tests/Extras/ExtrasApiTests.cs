using System.Net;
using Gamestash.Notify;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests.Extras;

public sealed class ExtrasApiTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    private async Task<HttpClient> Admin()
    {
        var c = _app.Browser();
        await (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();
        return c;
    }

    [Fact]
    public async Task Extras_notifier_is_the_one_the_app_uses()
    {
        await Admin();
        Assert.IsType<Gamestash.Extras.Notify.Notifier>(_app.Services.GetRequiredService<INotifier>());
    }

    [Fact]
    public async Task Notification_secrets_are_stored_but_only_shown_masked()
    {
        var c = await Admin();
        var put = await (await c.Put("/api/admin/notify", new
        {
            telegram = new { enabled = true, token = "123456:ABCDEFGHIJKLMNOPQRSTUVWXYZabcd", chat_id = "42" },
            kinds = new { cache_full = false },
        })).Json();
        Assert.Equal("••••abcd", put.GetProperty("telegram").GetProperty("token").GetString());
        Assert.False(put.GetProperty("kinds").GetProperty("cache_full").GetBoolean());
        Assert.True(put.GetProperty("kinds").GetProperty("new_version").GetBoolean());

        // the masked value isn't sent back: the token stays
        await (await c.Put("/api/admin/notify", new { telegram = new { enabled = true, chat_id = "43" } })).Json();
        var get = await (await c.GetAsync("/api/admin/notify")).Json();
        Assert.Equal("••••abcd", get.GetProperty("telegram").GetProperty("token").GetString());
        Assert.Equal("43", get.GetProperty("telegram").GetProperty("chat_id").GetString());
        Assert.DoesNotContain("ABCDEFGH", get.ToString());

        Assert.Equal("extras_ntfy_incomplete", await (await c.Post("/api/admin/notify/test", new { channel = "ntfy" })).Error(HttpStatusCode.BadRequest));
        Assert.Equal("extras_ntfy_server", await (await c.Post("/api/admin/notify/test", new
        {
            channel = "ntfy",
            form = new { ntfy = new { enabled = false, server = "", topic = "home" } },
        })).Error(HttpStatusCode.BadRequest));
    }

    [Fact]
    public async Task Admin_settings_need_an_admin_and_review_any_account()
    {
        var c = await Admin();
        var ha = await (await c.GetAsync("/api/admin/homeassistant")).Json();
        Assert.Equal("off", ha.GetProperty("status").GetProperty("status").GetString());
        Assert.Equal("homeassistant", ha.GetProperty("prefix").GetString());
        Assert.Equal("extras_ha_host", await (await c.Put("/api/admin/homeassistant", new { enabled = true, host = "" })).Error(HttpStatusCode.BadRequest));

        var dns = await (await c.GetAsync("/api/admin/dns-check")).Json();
        Assert.Equal(JsonValueKindString, dns.GetProperty("gamestash_ip").ValueKind);
        Assert.Equal("extras_dns_server", await (await c.Post("/api/admin/dns-check", new { dns_server = "nope", gamestash_ip = "192.168.1.20" })).Error(HttpStatusCode.BadRequest));

        var review = await (await c.GetAsync("/api/review?year=2026")).Json();
        Assert.Equal(2026, review.GetProperty("year").GetInt32());
        Assert.False(review.GetProperty("has_data").GetBoolean());

        var anon = _app.Browser();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/review")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/admin/notify")).StatusCode);
    }

    private const System.Text.Json.JsonValueKind JsonValueKindString = System.Text.Json.JsonValueKind.String;
}
