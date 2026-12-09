using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Gamestash.Auth;
using Gamestash.Extras.Notify;
using Gamestash.Web;

namespace Gamestash.Extras.HomeAssistant;

public static partial class HaEndpoints
{
    public sealed record In(bool Enabled, string? Host, int? Port, bool Tls, string? User, string? Password, string? Prefix);

    public static void MapHomeAssistant(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/homeassistant").RequireAccount(admin: true);

        g.MapGet("", (HaBridge b) => Out(b));

        g.MapPut("", (In f, HaBridge b) =>
        {
            b.Save(Apply(b.Current, f));
            return Out(b);
        });
    }

    private static object Out(HaBridge b) => new
    {
        b.Current.Enabled,
        b.Current.Host,
        b.Current.Port,
        b.Current.Tls,
        b.Current.User,
        Password = Secret.Mask(b.Current.Password),
        b.Current.Prefix,
        Status = b.Status,
        Entities = HaDiscovery.Entities.Select(e => new { Id = $"{e.Component}.{HaDiscovery.Base}_{e.Id}", Name = b.Texts.HaName(e.Id) }),
    };

    internal static HaSettings Apply(HaSettings s, In f)
    {
        var host = (f.Host ?? s.Host).Trim();
        var port = f.Port ?? s.Port;
        var prefix = (f.Prefix ?? s.Prefix).Trim().Trim('/');
        if (prefix.Length == 0) prefix = "homeassistant";
        if (host.Length > 0 && !ValidHost(host)) throw ApiException.BadRequest("extras_ha_host");
        if (f.Enabled && host.Length == 0) throw ApiException.BadRequest("extras_ha_host");
        if (port is < 1 or > 65535) throw ApiException.BadRequest("extras_ha_port");
        if (!Prefix().IsMatch(prefix)) throw ApiException.BadRequest("extras_ha_prefix");
        var user = f.User is null ? s.User : f.User.Trim() is { Length: > 0 } u ? u : null;
        return new HaSettings(f.Enabled, host, port, f.Tls, user, Secret.Merge(f.Password, s.Password), prefix);
    }

    private static bool ValidHost(string host)
    {
        if (host.Length > 254) return false;
        if (host.StartsWith('[') && host.EndsWith(']'))
            return IPAddress.TryParse(host[1..^1], out var v6) && v6.AddressFamily == AddressFamily.InterNetworkV6;
        return IPAddress.TryParse(host, out _) || HostName().IsMatch(host);
    }

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.\-]{0,253})$")]
    private static partial Regex HostName();

    [GeneratedRegex(@"^[A-Za-z0-9_\-]+(/[A-Za-z0-9_\-]+)*$")]
    private static partial Regex Prefix();
}
