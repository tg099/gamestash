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
    public async Task Gotify_posts_json_under_the_server_path_with_the_token_only_in_a_header()
    {
        using var req = NoticeMessages.Gotify(new GotifyChannel(true, "https://example.org/push/", "A-secret"), N);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://example.org/push/message", req.RequestUri!.ToString());
        Assert.Equal("A-secret", Assert.Single(req.Headers.GetValues("X-Gotify-Key")));
        Assert.Equal("application/json", req.Content!.Headers.ContentType!.MediaType);
        var body = await req.Content.ReadAsStringAsync();
        Assert.DoesNotContain("A-secret", body);
        using var json = JsonDocument.Parse(body);
        Assert.Equal(N.Title, json.RootElement.GetProperty("title").GetString());
        Assert.Equal(N.Message, json.RootElement.GetProperty("message").GetString());
        Assert.Equal(5, json.RootElement.GetProperty("priority").GetInt32());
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

    [Fact]
    public async Task Telegram_truncates_safely_without_breaking_tags_entities_or_surrogates()
    {
        var title = new string('&', 150) + string.Concat(Enumerable.Repeat("🚀", 120)) + "<end>";
        var message = string.Concat(Enumerable.Repeat("🎮<&>", 1500));
        using var req = NoticeMessages.Telegram(new TelegramChannel(true, "123456:ABCDEFGHIJKLMNOPQRSTUVWXYZ", "-100200"),
            new Notice(NoticeKind.Problem, title, message));
        var json = JsonDocument.Parse(await req.Content!.ReadAsStringAsync()).RootElement;
        var text = json.GetProperty("text").GetString()!;

        Assert.True(text.Length <= 4000, $"Expected <= 4000 chars, got {text.Length}");
        Assert.StartsWith("<b>", text);
        var closeIdx = text.IndexOf("</b>\n", StringComparison.Ordinal);
        Assert.True(closeIdx > 3);
        Assert.EndsWith("…", text);
        // every UTF-16 code unit must form valid Unicode scalar values (no split surrogates)
        Assert.All(text.EnumerateRunes(), r => Assert.NotEqual(System.Text.Rune.ReplacementChar, r));
        // no dangling HTML entities at truncation boundary (every '&' is '&amp;', '&lt;', or '&gt;')
        var body = text[(closeIdx + 5)..];
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] != '&') continue;
            Assert.True(
                body.AsSpan(i).StartsWith("&amp;") || body.AsSpan(i).StartsWith("&lt;") || body.AsSpan(i).StartsWith("&gt;"),
                $"Dangling entity at {i}: {body[i..Math.Min(body.Length, i + 10)]}");
        }
    }

    [Fact]
    public async Task Discord_truncates_on_surrogate_boundaries()
    {
        var title = string.Concat(Enumerable.Repeat("🚀", 200));
        var message = string.Concat(Enumerable.Repeat("🎮", 2500));
        using var req = NoticeMessages.Discord(new DiscordChannel(true, "https://discord.com/api/webhooks/1/abc"),
            new Notice(NoticeKind.Problem, title, message));
        var embed = JsonDocument.Parse(await req.Content!.ReadAsStringAsync()).RootElement.GetProperty("embeds")[0];
        var t = embed.GetProperty("title").GetString()!;
        var d = embed.GetProperty("description").GetString()!;
        Assert.True(t.Length <= 256);
        Assert.True(d.Length <= 4000);
        Assert.All(t.EnumerateRunes(), r => Assert.NotEqual(System.Text.Rune.ReplacementChar, r));
        Assert.All(d.EnumerateRunes(), r => Assert.NotEqual(System.Text.Rune.ReplacementChar, r));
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
    public void Settings_saved_before_gotify_keep_their_channels_and_filters()
    {
        using var data = new TempData();
        data.Settings.Set(NotifySettings.Key, new
        {
            ntfy = new NtfyChannel(true, "https://ntfy.example.org", "home"),
            discord = new DiscordChannel(),
            telegram = new TelegramChannel(),
            off = new[] { NoticeKind.Problem },
        });
        var s = data.Settings.Get<NotifySettings>(NotifySettings.Key)!;
        Assert.False(s.Gotify.Enabled);
        Assert.Equal([Channels.Ntfy], s.ActiveChannels());
        Assert.False(s.Wants(NoticeKind.Problem));
    }

    [Theory]
    [InlineData("", "secret", "extras_gotify_server")]
    [InlineData("ftp://example.org", "secret", "extras_gotify_server")]
    [InlineData("https://user:pass@example.org", "secret", "extras_gotify_server")]
    [InlineData("https://example.org/message?token=secret", "secret", "extras_gotify_server")]
    [InlineData("https://example.org/#path", "secret", "extras_gotify_server")]
    [InlineData("https://example.org", " ", "extras_gotify_token")]
    [InlineData("https://example.org", "bad\r\nheader", "extras_gotify_token")]
    public void Gotify_needs_a_server_address_and_an_app_token(string server, string token, string code)
    {
        var form = new NotifyForm.In(null, null, null, null, new NotifyForm.GotifyIn(true, server, token));
        Assert.Equal(code, Assert.Throws<ApiException>(() => NotifyForm.Apply(NotifySettings.Default, form)).Code);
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
        Assert.Equal("extras_ntfy_server", Assert.Throws<ApiException>(() => NotifyForm.Apply(s, new NotifyForm.In(new NotifyForm.NtfyIn(true, "", "home", null), null, null, null))).Code);
        Assert.Equal("extras_discord_webhook", Assert.Throws<ApiException>(() => NotifyForm.Apply(s, new NotifyForm.In(null, new NotifyForm.DiscordIn(true, "https://evil.example/hook"), null, null))).Code);
        Assert.Equal("extras_telegram_chat", Assert.Throws<ApiException>(() => NotifyForm.Apply(s, new NotifyForm.In(null, null, new NotifyForm.TelegramIn(true, "123456:ABCDEFGHIJKLMNOPQRSTUVWXYZ", "nope"), null))).Code);

        // empty ntfy.server is never considered an active channel
        var emptyServer = new NotifySettings(new NtfyChannel(true, "", "home"), new(), new(), []);
        Assert.Empty(emptyServer.ActiveChannels());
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
        []) { Gotify = new GotifyChannel(true, "https://gotify.example.org", "A-secret") };

    private Notifier Make(FakeHttp http, NotifySettings? s = null)
    {
        var n = new Notifier(_data.Settings, http, _time, NullLogger<Notifier>.Instance) { RetryDelays = [TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5)] };
        n.Save(s ?? AllChannels);
        return n;
    }

    [Fact]
    public async Task Every_channel_gets_the_notice_in_the_background()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Ok("""{"id":42,"appid":1}"""));
        using var n = Make(http);
        await n.StartAsync(default);
        n.Notify(NoticeKind.DownloadFinished, "Fertig", "Cyberpunk 2077 ist im Cache");
        await Wait.Until(() => http.Requests.Count == Channels.All.Length && n.Pending == 0);
        Assert.Equal(["api.telegram.org", "discord.com", "gotify.example.org", "ntfy.example.org"], http.Requests.Select(r => r.Uri.Host).Order());
        Assert.All(http.Requests, r => Assert.Contains("Cyberpunk 2077", r.Body));
        Assert.NotNull(n.Status[Channels.Ntfy].LastSentAt);
        Assert.NotNull(n.Status[Channels.Gotify].LastSentAt);
        await n.StopAsync(default);
    }

    [Fact]
    public async Task Repeats_and_switched_off_kinds_never_reach_the_queue()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Ok("""{"id":42,"appid":1}"""));
        using var n = Make(http, AllChannels with { Off = [NoticeKind.ImportFinished] });
        await n.StartAsync(default);
        n.Notify(NoticeKind.ImportFinished, "Import", "fertig");
        for (var i = 0; i < 50; i++) n.Notify(NoticeKind.CacheFull, "Voll", $"{i} GB gelöscht");
        await Wait.Until(() => http.Requests.Count == Channels.All.Length && n.Pending == 0);
        await Task.Delay(50);
        Assert.Equal(Channels.All.Length, http.Requests.Count);
        Assert.Equal(49, n.Suppressed);
        await n.StopAsync(default);
    }

    [Fact]
    public async Task Gotify_delivers_all_kinds_after_a_restart_and_retries_a_transient_error()
    {
        var kinds = Enum.GetValues<NoticeKind>();
        var attempts = 0;
        var http = new FakeHttp((_, _) => ++attempts == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : FakeHttp.Ok("""{"id":42,"appid":1}"""));
        _data.Settings.Set(NotifySettings.Key, NotifySettings.Default with { Gotify = AllChannels.Gotify });
        using var n = new Notifier(_data.Settings, http, _time, NullLogger<Notifier>.Instance) { RetryDelays = [TimeSpan.Zero] };
        await n.StartAsync(default);
        foreach (var kind in kinds) n.Notify(kind, kind.ToString(), "Nachricht");
        await Wait.Until(() => n.Pending == 0);
        await n.StopAsync(default);

        Assert.Equal(kinds.Length + 1, http.Requests.Count);
        Assert.Equal(http.Requests.First().Body, http.Requests.ElementAt(1).Body);
        Assert.All(http.Requests, r => Assert.Equal("https://gotify.example.org/message", r.Uri.AbsoluteUri));
        Assert.Equal(kinds.Select(k => k.ToString()), http.Requests.Skip(1).Select(r =>
        {
            using var json = JsonDocument.Parse(r.Body);
            return json.RootElement.GetProperty("title").GetString();
        }));
        Assert.False(n.Status[Channels.Gotify].LastAttemptFailed);
    }

    [Fact]
    public async Task Gotify_requires_a_message_receipt_and_reports_the_latest_attempt_even_in_the_same_second()
    {
        var response = """{"id":42,"appid":1}""";
        using var n = Make(new FakeHttp((_, _) => FakeHttp.Ok(response)));
        Task<Notifier.SendResult> Send() => n.SendAsync(Channels.Gotify, AllChannels, new Notice(NoticeKind.Problem, "T", "M"), default);
        Assert.True((await Send()).Ok);
        foreach (var invalid in new[] { "<html>Login</html>", "{}", """{"id":null}""", """{"id":0}""", "" })
        {
            response = invalid;
            var result = await Send();
            Assert.False(result.Ok);
            Assert.False(result.Retry);
            Assert.Equal("extras_gotify_response", result.Detail);
            Assert.True(n.Status[Channels.Gotify].LastAttemptFailed);
        }
        response = """{"id":43,"appid":1}""";
        Assert.True((await Send()).Ok);
        Assert.False(n.Status[Channels.Gotify].LastAttemptFailed);
    }

    [Fact]
    public async Task Gotify_does_not_retry_with_a_replaced_token()
    {
        var settings = NotifySettings.Default with { Gotify = AllChannels.Gotify };
        Action rotate = null!;
        var http = new FakeHttp((_, _) =>
        {
            rotate();
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        using var n = Make(http, settings);
        rotate = () => n.Save(settings with { Gotify = settings.Gotify with { Token = "A-new" } });
        await n.StartAsync(default);
        n.Notify(NoticeKind.Problem, "T", "M");
        await Wait.Until(() => n.Pending == 0);
        Assert.Single(http.Requests);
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
            "gotify.example.org" => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":"Unauthorized","errorDescription":"invalid token A\u002dsecret"}""") },
            _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMilliseconds(1)) } },
        });
        using var n = Make(http);
        await n.StartAsync(default);
        n.Notify(NoticeKind.Problem, "Problem", "Die Festplatte antwortet nicht");
        await Wait.Until(() => n.Pending == 0);
        Assert.Equal(3, http.Requests.Count(r => r.Uri.Host == "ntfy.example.org"));
        Assert.Single(http.Requests, r => r.Uri.Host == "discord.com");
        Assert.Single(http.Requests, r => r.Uri.Host == "gotify.example.org");
        Assert.Equal("HTTP 401: invalid token ••••", n.Status[Channels.Gotify].LastError);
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

    [Fact]
    public async Task Too_many_requests_reads_telegram_and_discord_json_retry_after_and_caps_it()
    {
        var tgHttp = new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"ok":false,"error_code":429,"description":"Too Many Requests: retry after 42","parameters":{"retry_after":42}}"""),
        });
        using var tgNotifier = Make(tgHttp);
        var tg = await tgNotifier.SendAsync(Channels.Telegram, AllChannels, new Notice(NoticeKind.Problem, "T", "M"), default);
        Assert.False(tg.Ok);
        Assert.True(tg.Retry);
        Assert.Equal(TimeSpan.FromSeconds(42), tg.RetryAfter);

        var dcHttp = new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"message":"You are being rate limited.","retry_after":1.25,"global":false}"""),
        });
        using var dcNotifier = Make(dcHttp);
        var dc = await dcNotifier.SendAsync(Channels.Discord, AllChannels, new Notice(NoticeKind.Problem, "T", "M"), default);
        Assert.Equal(TimeSpan.FromSeconds(1.25), dc.RetryAfter);

        var capHttp = new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"retry_after":999999}"""),
        });
        using var capNotifier = Make(capHttp);
        var capped = await capNotifier.SendAsync(Channels.Discord, AllChannels, new Notice(NoticeKind.Problem, "T", "M"), default);
        Assert.Equal(TimeSpan.FromMinutes(10), capped.RetryAfter);

        var hdrHttp = new FakeHttp((_, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r.Headers.TryAddWithoutValidation("Retry-After", "2.5");
            return r;
        });
        using var hdrNotifier = Make(hdrHttp);
        var hdr = await hdrNotifier.SendAsync(Channels.Discord, AllChannels, new Notice(NoticeKind.Problem, "T", "M"), default);
        Assert.Equal(TimeSpan.FromSeconds(2.5), hdr.RetryAfter);
    }

    [Fact]
    public async Task Slow_or_rate_limited_channel_does_not_block_other_channels()
    {
        var http = new FakeHttp((req, _) =>
        {
            if (req.RequestUri!.Host == "api.telegram.org")
            {
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"parameters":{"retry_after":30}}"""),
                };
            }
            return FakeHttp.Ok("""{"id":42,"appid":1}""");
        });
        using var n = Make(http);
        await n.StartAsync(default);
        n.Notify(NoticeKind.Problem, "Notice 1", "First");
        n.Notify(NoticeKind.DownloadFinished, "Notice 2", "Second");

        await Wait.Until(() =>
            http.Requests.Count(r => r.Uri.Host == "ntfy.example.org") == 2 &&
            http.Requests.Count(r => r.Uri.Host == "gotify.example.org") == 2 &&
            http.Requests.Count(r => r.Uri.Host == "discord.com") == 2 &&
            http.Requests.Count(r => r.Uri.Host == "api.telegram.org") == 1);

        await n.StopAsync(default);
    }
}
