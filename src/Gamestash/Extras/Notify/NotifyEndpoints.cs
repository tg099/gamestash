using Gamestash.Auth;
using Gamestash.Notify;
using Gamestash.Texts;
using Gamestash.Web;

namespace Gamestash.Extras.Notify;

public static class NotifyEndpoints
{
    public sealed record TestRequest(string Channel, NotifyForm.In? Form);
    public sealed record LanguageRequest(string? Language);

    public static void MapNotify(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/notify").RequireAccount(admin: true);

        // the language notices and Home Assistant names are written in; null follows the default again
        var lang = app.MapGroup("/api/admin/language").RequireAccount(admin: true);
        lang.MapGet("", (ServerLanguage l) => LanguageView(l));
        lang.MapPut("", (LanguageRequest req, ServerLanguage l) =>
        {
            if (req.Language is not null && !ServerLanguage.All.Contains(req.Language)) throw ApiException.BadRequest("input_invalid");
            l.Set(req.Language);
            return LanguageView(l);
        });

        g.MapGet("", (Notifier n) => NotifyForm.Out(n.Current, n.Status, n.Suppressed));

        g.MapPut("", (NotifyForm.In form, Notifier n) =>
        {
            n.Save(NotifyForm.Apply(n.Current, form));
            return NotifyForm.Out(n.Current, n.Status, n.Suppressed);
        });

        // tries one channel with what is in the form right now (saved or not), switched on or not
        g.MapPost("/test", async (TestRequest req, Notifier n, CancellationToken ct) =>
        {
            if (!Channels.All.Contains(req.Channel)) throw ApiException.BadRequest("input_invalid");
            var s = req.Form is null ? n.Current : NotifyForm.Apply(n.Current, ForTest(req.Channel, req.Form));
            var on = s with
            {
                Ntfy = s.Ntfy with { Enabled = true },
                Gotify = s.Gotify with { Enabled = true },
                Discord = s.Discord with { Enabled = true },
                Telegram = s.Telegram with { Enabled = true },
            };
            if (req.Channel == Channels.Ntfy && on.Ntfy.Server.Length == 0) throw ApiException.BadRequest("extras_ntfy_server");
            if (!on.ActiveChannels().Contains(req.Channel)) throw ApiException.BadRequest($"extras_{req.Channel}_incomplete");
            var r = await n.SendAsync(req.Channel, on, Notice.From(NoticeKind.NewVersion, n.Texts.Test()), ct);
            return new { r.Ok, r.Status, r.Detail };
        });
    }

    private static object LanguageView(ServerLanguage l) => new { l.Current, l.Default, l.Chosen };

    // A draft for another channel may still be incomplete or invalid.
    private static NotifyForm.In ForTest(string channel, NotifyForm.In f) => new(
        channel == Channels.Ntfy && f.Ntfy is { } n ? n with { Enabled = false } : null,
        channel == Channels.Discord && f.Discord is { } d ? d with { Enabled = false } : null,
        channel == Channels.Telegram && f.Telegram is { } t ? t with { Enabled = false } : null,
        null,
        channel == Channels.Gotify && f.Gotify is { } g ? g with { Enabled = false } : null);
}
