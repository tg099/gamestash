using Gamestash.Auth;
using Gamestash.Notify;
using Gamestash.Web;

namespace Gamestash.Extras.Notify;

public static class NotifyEndpoints
{
    public sealed record TestRequest(string Channel, NotifyForm.In? Form);

    public static void MapNotify(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/notify").RequireAccount(admin: true);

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
            var s = req.Form is null ? n.Current : NotifyForm.Apply(n.Current, Off(req.Form));
            var on = s with
            {
                Ntfy = s.Ntfy with { Enabled = true },
                Discord = s.Discord with { Enabled = true },
                Telegram = s.Telegram with { Enabled = true },
            };
            if (!on.ActiveChannels().Contains(req.Channel)) throw ApiException.BadRequest($"extras_{req.Channel}_incomplete");
            var r = await n.SendAsync(req.Channel, on, new Notice(NoticeKind.NewVersion, "Gamestash: Testnachricht",
                "Wenn du das liest, kommen die Benachrichtigungen von Gamestash an. Alles bereit."), ct);
            return new { r.Ok, r.Status, r.Detail };
        });
    }

    // validation of "enabled without topic" is for saving; a test only needs the one channel complete
    private static NotifyForm.In Off(NotifyForm.In f) => f with
    {
        Ntfy = f.Ntfy is null ? null : f.Ntfy with { Enabled = false },
        Discord = f.Discord is null ? null : f.Discord with { Enabled = false },
        Telegram = f.Telegram is null ? null : f.Telegram with { Enabled = false },
    };
}
