using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Gamestash.Notify;

namespace Gamestash.Extras.Notify;

public sealed record Notice(NoticeKind Kind, string Title, string Message)
{
    public static Notice From(NoticeKind kind, Texts.ServerText t) => new(kind, t.Title, t.Message);
}

/// <summary>One notice as each service wants it on the wire.</summary>
public static class NoticeMessages
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static HttpRequestMessage Build(string channel, NotifySettings s, Notice n) => channel switch
    {
        Channels.Ntfy => Ntfy(s.Ntfy, n),
        Channels.Gotify => Gotify(s.Gotify, n),
        Channels.Discord => Discord(s.Discord, n),
        Channels.Telegram => Telegram(s.Telegram, n),
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, null),
    };

    /// <summary>JSON publishing (POST to the server root): titles with umlauts don't fit into HTTP headers.</summary>
    public static HttpRequestMessage Ntfy(NtfyChannel c, Notice n)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, c.Server.TrimEnd('/') + "/")
        {
            Content = JsonContent.Create(new
            {
                topic = c.Topic,
                title = n.Title,
                message = n.Message,
                tags = new[] { NtfyTag(n.Kind) },
                priority = n.Kind is NoticeKind.Problem or NoticeKind.CacheFull ? 4 : 3,
            }, options: Json),
        };
        if (c.Token is { Length: > 0 } token) req.Headers.Authorization = new("Bearer", token);
        return req;
    }

    public static HttpRequestMessage Gotify(GotifyChannel c, Notice n) => new(HttpMethod.Post, c.Server.TrimEnd('/') + "/message")
    {
        Headers = { { "X-Gotify-Key", c.Token } },
        Content = JsonContent.Create(new { title = n.Title, message = n.Message, priority = 5 }, options: Json),
    };

    public static HttpRequestMessage Discord(DiscordChannel c, Notice n) => new(HttpMethod.Post, c.Webhook)
    {
        Content = JsonContent.Create(new
        {
            username = "Gamestash",
            embeds = new[] { new { title = Cut(n.Title, 256), description = Cut(n.Message, 4000), color = DiscordColor(n.Kind) } },
            allowed_mentions = new { parse = Array.Empty<string>() },
        }, options: Json),
    };

    public static HttpRequestMessage Telegram(TelegramChannel c, Notice n)
    {
        const int maxTotal = 4000;
        var titleHtml = Html(Cut(n.Title, 256));
        var msgBudget = Math.Max(0, maxTotal - "<b></b>\n".Length - titleHtml.Length);
        var msgHtml = CutHtml(n.Message, msgBudget);
        return new(HttpMethod.Post, $"https://api.telegram.org/bot{c.Token}/sendMessage")
        {
            Content = JsonContent.Create(new
            {
                chat_id = c.ChatId,
                text = $"<b>{titleHtml}</b>\n{msgHtml}",
                parse_mode = "HTML",
                disable_web_page_preview = true,
            }, options: Json),
        };
    }

    // Telegram's HTML mode only needs these three escaped; umlauts stay as they are
    private static string Html(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>ntfy turns known tags into emoji in front of the title.</summary>
    private static string NtfyTag(NoticeKind k) => k switch
    {
        NoticeKind.UpdateCached => "floppy_disk",
        NoticeKind.DownloadFinished => "white_check_mark",
        NoticeKind.CacheFull => "warning",
        NoticeKind.NewVersion => "sparkles",
        NoticeKind.GameRequested => "video_game",
        NoticeKind.ImportFinished => "package",
        _ => "rotating_light",
    };

    private static int DiscordColor(NoticeKind k) => k switch
    {
        NoticeKind.Problem => 0xE5484D,
        NoticeKind.CacheFull => 0xF29B26,
        NoticeKind.UpdateCached or NoticeKind.DownloadFinished or NoticeKind.ImportFinished => 0x30A46C,
        _ => 0x6A5AE0,
    };

    private static string Cut(string s, int max)
    {
        if (s.Length <= max) return s;
        if (max <= 0) return "";
        var limit = max - 1;
        var end = 0;
        var e = StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext())
        {
            var next = e.ElementIndex + e.GetTextElement().Length;
            if (next > limit) break;
            end = next;
        }
        return s[..end] + "…";
    }

    private static string CutHtml(string s, int maxEncodedLength)
    {
        if (maxEncodedLength <= 0) return "";
        var full = Html(s);
        if (full.Length <= maxEncodedLength) return full;

        var limit = maxEncodedLength - 1;
        var sb = new StringBuilder(Math.Min(full.Length, maxEncodedLength));
        var e = StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext())
        {
            var escaped = Html(e.GetTextElement());
            if (sb.Length + escaped.Length > limit) break;
            sb.Append(escaped);
        }
        sb.Append('…');
        return sb.ToString();
    }

    // Reverse proxies can return a login page with HTTP 200. Gotify returns the created message.
    public static bool GotifyAccepted(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
                && id.TryGetUInt64(out var value) && value > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Redact reflected credentials after JSON decoding and before shortening the error.</summary>
    public static string? Reason(string body, string? secret = null)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        string Short(string text) => Cut(string.IsNullOrEmpty(secret) ? text : text.Replace(secret, "••••", StringComparison.Ordinal), 200);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var name in new[] { "errorDescription", "description", "message", "error" })
                    if (doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                        return Short(v.GetString()!);
        }
        catch (JsonException)
        {
            // not JSON: plain text below
        }
        return Short(body.Trim());
    }
}
