using System.Text.Json;
using System.Text.RegularExpressions;
using Gamestash.Notify;
using Gamestash.Web;

namespace Gamestash.Extras.Notify;

public sealed record NtfyChannel(bool Enabled = false, string Server = "https://ntfy.sh", string Topic = "", string? Token = null);

public sealed record GotifyChannel(bool Enabled = false, string Server = "", string? Token = null);

public sealed record DiscordChannel(bool Enabled = false, string? Webhook = null);

public sealed record TelegramChannel(bool Enabled = false, string? Token = null, string ChatId = "");

/// <summary>Where notices go and which kinds people want. Stored in Settings; secrets never leave the server unmasked.</summary>
public sealed record NotifySettings(NtfyChannel Ntfy, DiscordChannel Discord, TelegramChannel Telegram, NoticeKind[] Off)
{
    public const string Key = "extras.notify";

    public static readonly NotifySettings Default = new(new(), new(), new(), []);

    // Settings saved before Gotify was added have no entry for it.
    public GotifyChannel Gotify { get; init; } = new();

    public bool Wants(NoticeKind kind) => !Off.Contains(kind);

    public IEnumerable<string> ActiveChannels()
    {
        if (Ntfy is { Enabled: true, Server.Length: > 0, Topic.Length: > 0 }) yield return Channels.Ntfy;
        if (Gotify is { Enabled: true, Server.Length: > 0, Token.Length: > 0 }) yield return Channels.Gotify;
        if (Discord is { Enabled: true, Webhook.Length: > 0 }) yield return Channels.Discord;
        if (Telegram is { Enabled: true, Token.Length: > 0, ChatId.Length: > 0 }) yield return Channels.Telegram;
    }
}

public static class Channels
{
    public const string Ntfy = "ntfy";
    public const string Gotify = "gotify";
    public const string Discord = "discord";
    public const string Telegram = "telegram";
    public static readonly string[] All = [Ntfy, Gotify, Discord, Telegram];
}

/// <summary>Shows that a secret is set without showing it: "••••3f9a".</summary>
public static class Secret
{
    public static string? Mask(string? value) => string.IsNullOrEmpty(value)
        ? null
        : value.Length >= 12 ? "••••" + value[^4..] : "••••";

    /// <summary>From a form: null keeps what is stored, "" removes it, anything else replaces it.</summary>
    public static string? Merge(string? incoming, string? stored) => incoming is null ? stored : incoming.Trim() is { Length: > 0 } v ? v : null;
}

/// <summary>The notification settings as the admin sheet sees and sends them.</summary>
public static partial class NotifyForm
{
    public sealed record NtfyIn(bool Enabled, string? Server, string? Topic, string? Token);
    public sealed record GotifyIn(bool Enabled, string? Server, string? Token);
    public sealed record DiscordIn(bool Enabled, string? Webhook);
    public sealed record TelegramIn(bool Enabled, string? Token, string? ChatId);
    public sealed record In(NtfyIn? Ntfy, DiscordIn? Discord, TelegramIn? Telegram, Dictionary<string, bool>? Kinds, GotifyIn? Gotify = null);

    public static string KindName(NoticeKind k) => JsonNamingPolicy.SnakeCaseLower.ConvertName(k.ToString());

    public static object Out(NotifySettings s, IReadOnlyDictionary<string, Notifier.ChannelStatus> status, long suppressed) => new
    {
        Ntfy = new { s.Ntfy.Enabled, s.Ntfy.Server, s.Ntfy.Topic, Token = Secret.Mask(s.Ntfy.Token) },
        Gotify = new { s.Gotify.Enabled, s.Gotify.Server, Token = Secret.Mask(s.Gotify.Token) },
        Discord = new { s.Discord.Enabled, Webhook = Secret.Mask(s.Discord.Webhook) },
        Telegram = new { s.Telegram.Enabled, Token = Secret.Mask(s.Telegram.Token), s.Telegram.ChatId },
        Kinds = Enum.GetValues<NoticeKind>().ToDictionary(KindName, s.Wants),
        Status = status,
        Suppressed = suppressed,
    };

    /// <summary>The stored settings with the form applied; throws with a code the UI explains.</summary>
    public static NotifySettings Apply(NotifySettings s, In f)
    {
        var ntfy = f.Ntfy is { } n
            ? new NtfyChannel(n.Enabled, (n.Server ?? s.Ntfy.Server).Trim().TrimEnd('/'), (n.Topic ?? s.Ntfy.Topic).Trim(), Secret.Merge(n.Token, s.Ntfy.Token))
            : s.Ntfy;
        var gotify = f.Gotify is { } g
            ? new GotifyChannel(g.Enabled, (g.Server ?? s.Gotify.Server).Trim().TrimEnd('/'), Secret.Merge(g.Token, s.Gotify.Token))
            : s.Gotify;
        var discord = f.Discord is { } d ? new DiscordChannel(d.Enabled, Secret.Merge(d.Webhook, s.Discord.Webhook)) : s.Discord;
        var telegram = f.Telegram is { } t
            ? new TelegramChannel(t.Enabled, Secret.Merge(t.Token, s.Telegram.Token), (t.ChatId ?? s.Telegram.ChatId).Trim())
            : s.Telegram;
        var off = f.Kinds is null
            ? s.Off
            : Enum.GetValues<NoticeKind>().Where(k => f.Kinds.TryGetValue(KindName(k), out var on) ? !on : s.Off.Contains(k)).ToArray();

        if (ntfy.Server.Length > 0 && !IsHttpUrl(ntfy.Server)) throw ApiException.BadRequest("extras_ntfy_server");
        if (ntfy.Topic.Length > 0 && !NtfyTopic().IsMatch(ntfy.Topic)) throw ApiException.BadRequest("extras_ntfy_topic");
        if (ntfy.Enabled && (ntfy.Server.Length == 0 || ntfy.Topic.Length == 0)) throw ApiException.BadRequest(ntfy.Server.Length == 0 ? "extras_ntfy_server" : "extras_ntfy_topic");
        if ((gotify.Enabled || gotify.Server.Length > 0) && !IsGotifyServer(gotify.Server)) throw ApiException.BadRequest("extras_gotify_server");
        // A test with a different address must not send the saved key to that server.
        if (gotify.Server != s.Gotify.Server && s.Gotify.Token is not null && f.Gotify?.Token is null)
            throw ApiException.BadRequest("extras_gotify_server_changed");
        if ((gotify.Enabled && gotify.Token is null) || gotify.Token?.Any(c => c is < '!' or > '~') == true)
            throw ApiException.BadRequest("extras_gotify_token");
        if (discord.Webhook is { } hook && !DiscordHook().IsMatch(hook)) throw ApiException.BadRequest("extras_discord_webhook");
        if (discord.Enabled && discord.Webhook is null) throw ApiException.BadRequest("extras_discord_webhook");
        if (telegram.Token is { } tok && !TelegramToken().IsMatch(tok)) throw ApiException.BadRequest("extras_telegram_token");
        if (telegram.ChatId.Length > 0 && !TelegramChat().IsMatch(telegram.ChatId)) throw ApiException.BadRequest("extras_telegram_chat");
        if (telegram.Enabled && (telegram.Token is null || telegram.ChatId.Length == 0)) throw ApiException.BadRequest(telegram.Token is null ? "extras_telegram_token" : "extras_telegram_chat");

        return new NotifySettings(ntfy, discord, telegram, off) { Gotify = gotify };
    }

    private static bool IsHttpUrl(string s) =>
        Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) && string.IsNullOrEmpty(u.Query);

    private static bool IsGotifyServer(string s) =>
        Uri.TryCreate(s, UriKind.Absolute, out var u) && u.IsWellFormedOriginalString()
        && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
        && u.UserInfo.Length == 0 && u.Query.Length == 0 && u.Fragment.Length == 0;

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex NtfyTopic();

    [GeneratedRegex(@"^https://(discord\.com|discordapp\.com|canary\.discord\.com|ptb\.discord\.com)/api/webhooks/\d+/[A-Za-z0-9_-]+$")]
    private static partial Regex DiscordHook();

    [GeneratedRegex(@"^\d{3,}:[A-Za-z0-9_-]{20,}$")]
    private static partial Regex TelegramToken();

    [GeneratedRegex(@"^(-?\d{1,20}|@[A-Za-z0-9_]{4,64})$")]
    private static partial Regex TelegramChat();
}
