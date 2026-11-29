using System.Net;
using System.Text.Json;
using Gamestash.Extras.Notify;
using Gamestash.Notify;
using Gamestash.Web;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests.Extras;

public sealed class NoticeGateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Same_notice_is_held_back_for_hours_then_allowed_again()
    {
        var gate = new NoticeGate(now: T0);
        Assert.Equal(NoticeGate.Verdict.Send, gate.Admit(NoticeKind.Problem, "Fehler", "A", T0));
        Assert.Equal(NoticeGate.Verdict.Duplicate, gate.Admit(NoticeKind.Problem, "Fehler", "A", T0.AddMinutes(30)));
        Assert.Equal(NoticeGate.Verdict.Send, gate.Admit(NoticeKind.Problem, "Fehler", "B", T0.AddMinutes(31)));
        Assert.Equal(NoticeGate.Verdict.Send, gate.Admit(NoticeKind.Problem, "Fehler", "A", T0 + NoticeGate.Repeat));
    }

    [Fact]
    public void Cache_full_goes_out_once_a_day_whatever_the_text()
    {
        var gate = new NoticeGate(now: T0);
        Assert.Equal(NoticeGate.Verdict.Send, gate.Admit(NoticeKind.CacheFull, "Voll", "12 GB gelöscht", T0));
        // MakeRoom runs every 30 s while the cache stays full, each time with other numbers
        for (var i = 1; i < 100; i++)
            Assert.Equal(NoticeGate.Verdict.Cooldown, gate.Admit(NoticeKind.CacheFull, "Voll", $"{i} GB gelöscht", T0.AddMinutes(i * 10)));
        Assert.Equal(NoticeGate.Verdict.Send, gate.Admit(NoticeKind.CacheFull, "Voll", "3 GB gelöscht", T0.AddDays(1)));
    }

    [Fact]
    public void Cooldown_survives_a_restart()
    {
        var first = new NoticeGate(now: T0);
        first.Admit(NoticeKind.CacheFull, "Voll", "x", T0);
        var again = new NoticeGate(first.LastOfKind(), T0.AddHours(1));
        Assert.Equal(NoticeGate.Verdict.Cooldown, again.Admit(NoticeKind.CacheFull, "Voll", "y", T0.AddHours(2)));
    }

    [Fact]
    public void Rate_limit_allows_a_burst_then_one_every_few_minutes()
    {
        var gate = new NoticeGate(now: T0);
        for (var i = 0; i < NoticeGate.Burst; i++)
            Assert.Equal(NoticeGate.Verdict.Send, gate.Admit(NoticeKind.DownloadFinished, "Fertig", $"Spiel {i}", T0));
        Assert.Equal(NoticeGate.Verdict.RateLimited, gate.Admit(NoticeKind.DownloadFinished, "Fertig", "Spiel X", T0.AddSeconds(5)));
        Assert.Equal(NoticeGate.Verdict.Send, gate.Admit(NoticeKind.DownloadFinished, "Fertig", "Spiel Y", T0 + NoticeGate.Refill));
        Assert.Equal(NoticeGate.Verdict.RateLimited, gate.Admit(NoticeKind.DownloadFinished, "Fertig", "Spiel Z", T0 + NoticeGate.Refill));
    }
}

public sealed class NoticeMessageTests
{
    private static readonly Notice N = new(NoticeKind.UpdateCached, "Update für Counter-Strike 2 geladen", "1,2 GB <neu> & bereit");

    [Fact]
    public async Task Ntfy_publishes_json_to_the_server_root_with_bearer_token()
    {
        using var req = NoticeMessages.Ntfy(new NtfyChannel(true, "https://ntfy.example.org/", "gamestash_home", "tk_secret"), N);
        Assert.Equal("https://ntfy.example.org/", req.RequestUri!.ToString());
        Assert.Equal("Bearer tk_secret", req.Headers.Authorization!.ToString());
        var json = JsonDocument.Parse(await req.Content!.ReadAsStringAsync()).RootElement;
        Assert.Equal("gamestash_home", json.GetProperty("topic").GetString());
        Assert.Equal(N.Title, json.GetProperty("title").GetString());
        Assert.Equal(N.Message, json.GetProperty("message").GetString());
        Assert.Equal("floppy_disk", json.GetProperty("tags")[0].GetString());
        Assert.Equal(3, json.GetProperty("priority").GetInt32());
    }

    [Fact]
    public async Task Discord_sends_an_embed_without_mentions()
    {
        using var req = NoticeMessages.Discord(new DiscordChannel(true, "https://discord.com/api/webhooks/1/abc"), N);
        Assert.Equal("https://discord.com/api/webhooks/1/abc", req.RequestUri!.ToString());
        var json = JsonDocument.Parse(await req.Content!.ReadAsStringAsync()).RootElement;
        Assert.Equal("Gamestash", json.GetProperty("username").GetString());
        var embed = json.GetProperty("embeds")[0];
        Assert.Equal(N.Title, embed.GetProperty("title").GetString());
        Assert.Equal(N.Message, embed.GetProperty("description").GetString());
        Assert.Equal(0, json.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());
    }

    [Fact]
    public async Task Telegram_escapes_html_and_bolds_the_title()
    {
        using var req = NoticeMessages.Telegram(new TelegramChannel(true, "123456:ABCDEFGHIJKLMNOPQRSTUVWXYZ", "-100200"), N);
        Assert.Equal("https://api.telegram.org/bot123456:ABCDEFGHIJKLMNOPQRSTUVWXYZ/sendMessage", req.RequestUri!.ToString());
        var json = JsonDocument.Parse(await req.Content!.ReadAsStringAsync()).RootElement;
        Assert.Equal("-100200", json.GetProperty("chat_id").GetString());
        Assert.Equal("HTML", json.GetProperty("parse_mode").GetString());
        Assert.Equal("<b>Update für Counter-Strike 2 geladen</b>\n1,2 GB &lt;neu&gt; &amp; bereit", json.GetProperty("text").GetString());
    }

    [Fact]
    public void Error_reasons_come_from_each_service_format()
    {
        Assert.Equal("Bad Request: chat not found", NoticeMessages.Reason("""{"ok":false,"error_code":400,"description":"Bad Request: chat not found"}"""));
        Assert.Equal("Unknown Webhook", NoticeMessages.Reason("""{"message":"Unknown Webhook","code":10015}"""));
        Assert.Equal("unauthorized", NoticeMessages.Reason("""{"code":40101,"http":401,"error":"unauthorized"}"""));
        Assert.Equal("Bad Gateway", NoticeMessages.Reason("Bad Gateway\n"));
    }
}

public sealed class NotifySettingsTests
{
    [Fact]
    public void Secrets_are_masked_kept_replaced_or_removed()
    {
        Assert.Null(Secret.Mask(null));
        Assert.Equal("••••", Secret.Mask("short"));
        Assert.Equal("••••wxyz", Secret.Mask("abcdefghijklmnopqrstuvwxyz"));
        Assert.Equal("old", Secret.Merge(null, "old"));
        Assert.Null(Secret.Merge("", "old"));
        Assert.Equal("new", Secret.Merge(" new ", "old"));
    }

    [Fact]
    public void Form_is_applied_and_checked()
    {
        var s = NotifyForm.Apply(NotifySettings.Default, new NotifyForm.In(
            new NotifyForm.NtfyIn(true, "https://ntfy.sh/", "gamestash-home", "tk_abc"),
            new NotifyForm.DiscordIn(false, null),
            new NotifyForm.TelegramIn(false, null, null),
            new() { ["cache_full"] = false, ["new_version"] = true }));
        Assert.Equal("https://ntfy.sh", s.Ntfy.Server);
        Assert.Equal("tk_abc", s.Ntfy.Token);
        Assert.False(s.Wants(NoticeKind.CacheFull));
        Assert.True(s.Wants(NoticeKind.NewVersion));
        Assert.Equal([Channels.Ntfy], s.ActiveChannels());

        // the token isn't sent back by the UI: it stays
        var again = NotifyForm.Apply(s, new NotifyForm.In(new NotifyForm.NtfyIn(true, null, null, null), null, null, null));
        Assert.Equal("tk_abc", again.Ntfy.Token);
        Assert.False(again.Wants(NoticeKind.CacheFull));

        Assert.Equal("extras_ntfy_topic", Assert.Throws<ApiException>(() => NotifyForm.Apply(s, new NotifyForm.In(new NotifyForm.NtfyIn(true, null, "a b", null), null, null, null))).Code);
        Assert.Equal("extras_discord_webhook", Assert.Throws<ApiException>(() => NotifyForm.Apply(s, new NotifyForm.In(null, new NotifyForm.DiscordIn(true, "https://evil.example/hook"), null, null))).Code);
        Assert.Equal("extras_telegram_chat", Assert.Throws<ApiException>(() => NotifyForm.Apply(s, new NotifyForm.In(null, null, new NotifyForm.TelegramIn(true, "123456:ABCDEFGHIJKLMNOPQRSTUVWXYZ", "nope"), null))).Code);
    }
}

public sealed class NotifierQueueTests : IDisposable
{
    private readonly TempData _data = new();
    private readonly TestTime _time = new(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero));

    public void Dispose() => _data.Dispose();

    private static NotifySettings AllChannels => new(
        new NtfyChannel(true, "https://ntfy.example.org", "home"),
        new DiscordChannel(true, "https://discord.com/api/webhooks/1/abc"),
        new TelegramChannel(true, "123456:ABCDEFGHIJKLMNOPQRSTUVWXYZ", "42"),
        []);

    private Notifier Make(FakeHttp http, NotifySettings? s = null)
    {
        var n = new Notifier(_data.Settings, http, _time, NullLogger<Notifier>.Instance) { RetryDelays = [TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5)] };
        n.Save(s ?? AllChannels);
        return n;
    }

    [Fact]
    public async Task Every_channel_gets_the_notice_in_the_background()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Ok());
        using var n = Make(http);
        await n.StartAsync(default);
        n.Notify(NoticeKind.DownloadFinished, "Fertig", "Cyberpunk 2077 ist im Cache");
        await Wait.Until(() => http.Requests.Count == 3 && n.Pending == 0);
        Assert.Equal(["api.telegram.org", "discord.com", "ntfy.example.org"], http.Requests.Select(r => r.Uri.Host).Order());
        Assert.All(http.Requests, r => Assert.Contains("Cyberpunk 2077", r.Body));
        Assert.NotNull(n.Status[Channels.Ntfy].LastSentAt);
        await n.StopAsync(default);
    }

    [Fact]
    public async Task Repeats_and_switched_off_kinds_never_reach_the_queue()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Ok());
        using var n = Make(http, AllChannels with { Off = [NoticeKind.ImportFinished] });
        await n.StartAsync(default);
        n.Notify(NoticeKind.ImportFinished, "Import", "fertig");
        for (var i = 0; i < 50; i++) n.Notify(NoticeKind.CacheFull, "Voll", $"{i} GB gelöscht");
        await Wait.Until(() => http.Requests.Count == 3 && n.Pending == 0);
        await Task.Delay(50);
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal(49, n.Suppressed);
        await n.StopAsync(default);
    }

    [Fact]
    public async Task Server_errors_are_retried_client_errors_are_not()
    {
        var ntfyCalls = 0;
        var http = new FakeHttp((req, _) => req.RequestUri!.Host switch
        {
            // ntfy fails twice, then works
            "ntfy.example.org" => Interlocked.Increment(ref ntfyCalls) <= 2 ? new HttpResponseMessage(HttpStatusCode.BadGateway) : FakeHttp.Ok(),
            // a deleted Discord webhook: retrying doesn't help
            "discord.com" => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"Unknown Webhook"}""") },
            _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMilliseconds(1)) } },
        });
        using var n = Make(http);
        await n.StartAsync(default);
        n.Notify(NoticeKind.Problem, "Problem", "Die Festplatte antwortet nicht");
        await Wait.Until(() => n.Pending == 0);
        Assert.Equal(3, http.Requests.Count(r => r.Uri.Host == "ntfy.example.org"));
        Assert.Single(http.Requests, r => r.Uri.Host == "discord.com");
        Assert.Equal(4, http.Requests.Count(r => r.Uri.Host == "api.telegram.org"));
        Assert.Equal("HTTP 404: Unknown Webhook", n.Status[Channels.Discord].LastError);
        Assert.NotNull(n.Status[Channels.Ntfy].LastSentAt);
        await n.StopAsync(default);
    }

    [Fact]
    public async Task Nothing_throws_back_to_the_caller()
    {
        var http = new FakeHttp((_, _) => throw new HttpRequestException("network down"));
        using var n = Make(http);
        await n.StartAsync(default);
        n.Notify(NoticeKind.Problem, "Problem", "a");
        await Wait.Until(() => n.Pending == 0);
        Assert.Equal("network down", n.Status[Channels.Telegram].LastError);
        await n.StopAsync(default);
    }
}
