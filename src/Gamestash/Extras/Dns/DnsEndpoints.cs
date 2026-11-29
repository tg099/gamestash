using Gamestash.Auth;
using Gamestash.Extras.Notify;

namespace Gamestash.Extras.Dns;

public static class DnsEndpoints
{
    public sealed record In(string? DnsServer, string? GamestashIp, string? FailoverName, string? TechnitiumUrl, string? TechnitiumToken);

    public static void MapDnsCheck(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/dns-check").RequireAccount(admin: true);

        // the form: what was entered last time, or good guesses
        g.MapGet("", (DnsCheck check) =>
        {
            var s = check.Saved;
            return new
            {
                DnsServer = s.DnsServer.Length > 0 ? s.DnsServer : DnsCheck.GuessDnsServer() ?? "",
                GamestashIp = s.GamestashIp.Length > 0 ? s.GamestashIp : DnsCheck.GuessOwnIp() ?? "",
                FailoverName = s.FailoverName,
                s.TechnitiumUrl,
                TechnitiumToken = Secret.Mask(s.TechnitiumToken),
                GuessIp = DnsCheck.GuessOwnIp(),
                Saved = s.DnsServer.Length > 0,
            };
        });

        g.MapPost("", async (In f, DnsCheck check, CancellationToken ct) =>
        {
            var old = check.Saved;
            var s = new DnsCheckSettings(
                (f.DnsServer ?? old.DnsServer).Trim(),
                (f.GamestashIp ?? old.GamestashIp).Trim(),
                (f.FailoverName ?? old.FailoverName).Trim().TrimEnd('.'),
                (f.TechnitiumUrl ?? old.TechnitiumUrl).Trim(),
                Secret.Merge(f.TechnitiumToken, old.TechnitiumToken));
            var result = await check.RunAsync(s, ct);
            // only what made a check possible is kept for next time
            check.Save(s);
            return result;
        });
    }
}
