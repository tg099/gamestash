using Gamestash.Auth;
using Gamestash.Data;
using Gamestash.Web;

namespace Gamestash.Import;

/// <summary>
/// Optional steps of the overview's setup checklist the admins have put away ("I have no LanCache").
/// One list for the whole instance, so every admin sees the same checklist.
/// </summary>
public static class SetupHints
{
    public const string Key = "setup.hidden";

    /// <summary>What can be hidden; required steps can't, they go away once done.</summary>
    public static readonly string[] Known = ["import"];

    public sealed record Body(string[]? Hidden);

    public static string[] Hidden(Settings settings) => (settings.Get<string[]>(Key) ?? []).Where(Known.Contains).ToArray();

    public static IEndpointRouteBuilder MapSetupHints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/setup").RequireAccount(admin: true);
        g.MapGet("", (Settings s) => new Body(Hidden(s)));
        // the whole list each time: hiding and showing again are the same call
        g.MapPut("", (Body body, Settings s) =>
        {
            if (body.Hidden is null || body.Hidden.Any(h => !Known.Contains(h))) throw ApiException.BadRequest("input_invalid");
            var hidden = body.Hidden.Distinct().Order(StringComparer.Ordinal).ToArray();
            s.Set(Key, hidden);
            return new Body(hidden);
        });
        return app;
    }
}
