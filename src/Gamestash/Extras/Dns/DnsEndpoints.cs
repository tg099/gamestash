using System.Net;
using Gamestash.Auth;
using Gamestash.Extras.Notify;
using Gamestash.Proxy;
using Gamestash.Web;

namespace Gamestash.Extras.Dns;

public static class DnsEndpoints
{
    public sealed record In(string? DnsServer, string? GamestashIp, string? FailoverName, string? TechnitiumUrl, string? TechnitiumToken);

    public sealed record SetupIn(string? Kind, string? GamestashIp, string? DnsServer);

    /// <summary>Access for the automatic setup; null keeps what is stored, "" removes a secret.</summary>
    public sealed record ApplyIn(string Kind, string? Url, string? User, string? Secret, bool Failover = true);

    public sealed record ServerIn(bool Enabled, string? Forwarders);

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
                s.Kind,
            };
        });

        g.MapPost("", async (In f, DnsCheck check, CancellationToken ct) =>
        {
            var old = check.Saved;
            var s = old with
            {
                DnsServer = (f.DnsServer ?? old.DnsServer).Trim(),
                GamestashIp = (f.GamestashIp ?? old.GamestashIp).Trim(),
                FailoverName = (f.FailoverName ?? old.FailoverName).Trim().TrimEnd('.'),
                TechnitiumUrl = (f.TechnitiumUrl ?? old.TechnitiumUrl).Trim(),
                TechnitiumToken = Secret.Merge(f.TechnitiumToken, old.TechnitiumToken),
            };
            var result = await check.RunAsync(s, ct);
            // only what made a check possible is kept for next time
            check.Save(s);
            return result;
        });

        // "test from this PC": the browser loads a game name; if it arrives on the cache port, the PC's DNS is right
        g.MapPost("/pc", (PcCheck pc, DnsCheck check) =>
        {
            var nonce = pc.Create();
            return new { Nonce = nonce, Url = $"http://{DnsCheck.SteamName}{PcCheck.Prefix}/{nonce}" };
        });
        g.MapGet("/pc/{nonce}", (string nonce, PcCheck pc) =>
            pc.Get(nonce) is { } e ? Results.Ok(new { Seen = e.SeenAt is not null, e.Client, e.SeenAt }) : ApiException.Result(StatusCodes.Status404NotFound, "not_found"));

        var setup = app.MapGroup("/api/admin/dns-setup").RequireAccount(admin: true);

        // everything the setup page needs: the chosen kind, the address, the export links, the own DNS and the automatic setup
        setup.MapGet("", (HttpContext ctx, DnsCheck check, DnsApply apply, GamestashDns own, CacheDomains domains, GamestashConfig config) =>
            Setup(ctx, check, apply, own, domains, config));

        setup.MapPut("", (SetupIn f, HttpContext ctx, DnsCheck check, DnsApply apply, GamestashDns own, CacheDomains domains, GamestashConfig config) =>
        {
            var s = check.Saved;
            if (f.Kind is not null && f.Kind.Length > 0 && !DnsKinds.Known(f.Kind)) throw ApiException.BadRequest("extras_dns_kind");
            if (f.GamestashIp is { Length: > 0 } ip && !IPAddress.TryParse(ip.Trim(), out _)) throw ApiException.BadRequest("extras_dns_ip");
            if (f.DnsServer is { Length: > 0 } ds) DnsCheck.ParseServer(ds);
            check.Save(s with
            {
                Kind = f.Kind ?? s.Kind,
                GamestashIp = f.GamestashIp?.Trim() ?? s.GamestashIp,
                DnsServer = f.DnsServer?.Trim() ?? s.DnsServer,
            });
            return Setup(ctx, check, apply, own, domains, config);
        });

        setup.MapPost("/detect", async (SetupIn f, DnsDetect detect, DnsCheck check, CancellationToken ct) =>
        {
            var server = f.DnsServer is { Length: > 0 } ds ? ds : check.Saved.DnsServer is { Length: > 0 } saved ? saved : DnsCheck.GuessDnsServer() ?? "";
            return await detect.RunAsync(DnsCheck.ParseServer(server), ct);
        });

        setup.MapPost("/apply", async (ApplyIn f, DnsCheck check, DnsApply apply, CancellationToken ct) =>
        {
            if (!DnsKinds.Automatic.Contains(f.Kind)) throw ApiException.BadRequest("extras_dns_kind");
            var s = check.Saved;
            if (!IPAddress.TryParse(s.GamestashIp.Trim(), out _))
                s = s with { GamestashIp = DnsCheck.GuessOwnIp() ?? "" };
            s = f.Kind switch
            {
                DnsKinds.Technitium => s with { TechnitiumUrl = f.Url?.Trim() ?? s.TechnitiumUrl, TechnitiumToken = Secret.Merge(f.Secret, s.TechnitiumToken) },
                DnsKinds.Pihole => s with { PiholeUrl = f.Url?.Trim() ?? s.PiholeUrl, PiholePassword = f.Secret is null ? s.PiholePassword : apply.Protect(f.Secret.Trim()) },
                _ => s with { AdguardUrl = f.Url?.Trim() ?? s.AdguardUrl, AdguardUser = f.User?.Trim() ?? s.AdguardUser, AdguardPassword = f.Secret is null ? s.AdguardPassword : apply.Protect(f.Secret.Trim()) },
            };
            check.Save(s with { Kind = f.Kind });
            return await apply.ApplyAsync(f.Kind, f.Failover, ct);
        });

        setup.MapPost("/remove", async (SetupIn f, DnsApply apply, CancellationToken ct) =>
        {
            if (f.Kind is null || !DnsKinds.Automatic.Contains(f.Kind)) throw ApiException.BadRequest("extras_dns_kind");
            return await apply.RemoveAsync(f.Kind, ct);
        });

        // Gamestash's own DNS server
        setup.MapPut("/server", async (ServerIn f, GamestashDns own, DnsCheck check, CancellationToken ct) =>
        {
            var forwarders = (f.Forwarders ?? own.Saved.Forwarders).Trim();
            foreach (var x in forwarders.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
                if (!IPEndPoint.TryParse(x, out _)) throw ApiException.BadRequest("extras_dns_forwarders");
            await own.SaveAsync(new DnsServerSettings(f.Enabled, forwarders), ct);
            if (f.Enabled && check.Saved.Kind != DnsKinds.Gamestash) check.Save(check.Saved with { Kind = DnsKinds.Gamestash });
            return own.Now();
        });

        // the configurations, for DNS servers that fetch them (AdGuard's filter lists, a cron job with curl):
        // only names and Gamestash's address, nothing secret, so no sign-in
        app.MapGet("/dns/{file}", (string file, DnsCheck check, CacheDomains domains, GamestashConfig config) =>
        {
            if (!DnsExports.Files.TryGetValue(file, out var f)) return Results.NotFound();
            if (Options(check, config) is not { } o) return Results.Text("# Gamestash: enter Gamestash's address under Settings → Network and DNS first\n", "text/plain", statusCode: 409);
            return Results.Text(DnsExports.Render(file, DnsNames.From(domains), o), f.ContentType + "; charset=utf-8");
        });
    }

    private static DnsExports.Options? Options(DnsCheck check, GamestashConfig config)
    {
        var s = check.Saved;
        var ip = IPAddress.TryParse(s.GamestashIp.Trim(), out var saved) ? saved : IPAddress.TryParse(DnsCheck.GuessOwnIp(), out var guessed) ? guessed : null;
        if (ip is null) return null;
        var host = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();
        return new DnsExports.Options(ip, s.FailoverName is { Length: > 0 } fo ? fo : null, config.UpstreamDns,
            Serial: (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Source: $"http://{host}:{config.WebPort}/dns/");
    }

    private static object Setup(HttpContext ctx, DnsCheck check, DnsApply apply, GamestashDns own, CacheDomains domains, GamestashConfig config)
    {
        var s = check.Saved;
        var ip = s.GamestashIp.Length > 0 ? s.GamestashIp : DnsCheck.GuessOwnIp() ?? "";
        var names = DnsNames.From(domains);
        var o = Options(check, config);
        // the address other machines fetch the files from: Gamestash's own, on the web UI's port
        var host = IPAddress.TryParse(ip, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip;
        var state = apply.State;
        return new
        {
            s.Kind,
            GamestashIp = ip,
            GuessIp = DnsCheck.GuessOwnIp(),
            DnsServer = s.DnsServer.Length > 0 ? s.DnsServer : DnsCheck.GuessDnsServer() ?? "",
            Names = names.Count,
            Platforms = names.ByService.Count,
            FileBase = host.Length > 0 ? $"http://{host}:{config.WebPort}/dns/" : null,
            Files = DnsKinds.All.Select(k => (k, DnsExports.FileOf(k))).Where(x => x.Item2 is not null).ToDictionary(x => x.k, x => x.Item2!),
            Previews = o is null ? null : DnsKinds.All
                .Select(k => (k, DnsExports.FileOf(k)))
                .Where(x => x.Item2 is not null)
                .ToDictionary(x => x.k, x => Preview(DnsExports.Render(x.Item2!, names, o))),
            Upstream = config.UpstreamDns,
            CachePort = config.CachePort,
            Server = own.Now(),
            ServerForwarders = own.Saved.Forwarders,
            Access = new
            {
                s.TechnitiumUrl,
                TechnitiumToken = Secret.Mask(s.TechnitiumToken),
                s.PiholeUrl,
                PiholePassword = s.PiholePassword is null ? null : "••••",
                s.AdguardUrl,
                s.AdguardUser,
                AdguardPassword = s.AdguardPassword is null ? null : "••••",
                s.FailoverName,
            },
            Apply = new { state.Kind, state.Auto, state.AppliedAt, state.Error, state.Detail, state.Failover },
            FailoverDefault = DnsApply.FailoverName,
        };
    }

    /// <summary>Long files are shown shortened in the page; the full file is a link away.</summary>
    private static object Preview(string text)
    {
        var lines = text.Split('\n');
        const int Max = 14;
        return new { Text = lines.Length > Max + 2 ? string.Join('\n', lines.Take(Max)) : text.TrimEnd('\n'), Lines = lines.Length - 1, Cut = lines.Length > Max + 2 };
    }
}
