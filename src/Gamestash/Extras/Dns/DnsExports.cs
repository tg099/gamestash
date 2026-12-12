using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gamestash.Proxy;

namespace Gamestash.Extras.Dns;

/// <summary>The DNS servers Gamestash explains, exports for and (some of them) sets up itself.</summary>
public static class DnsKinds
{
    public const string Technitium = "technitium";
    public const string Pihole = "pihole";
    public const string Adguard = "adguard";
    public const string Dnsmasq = "dnsmasq";
    public const string Openwrt = "openwrt";
    public const string Unbound = "unbound";
    public const string Bind = "bind";
    public const string LancacheDns = "lancache_dns";
    /// <summary>Gamestash answers DNS itself (GamestashDns).</summary>
    public const string Gamestash = "gamestash";

    public static readonly string[] All = [Technitium, Pihole, Adguard, Dnsmasq, Openwrt, Unbound, Bind, LancacheDns, Gamestash];

    /// <summary>Kinds whose configuration Gamestash can write through their API.</summary>
    public static readonly string[] Automatic = [Technitium, Pihole, Adguard];

    public static bool Known(string? kind) => kind is not null && All.Contains(kind);
}

/// <summary>
/// The game download names as DNS servers need them: every name on the cache-domains list with all its
/// subdomains ("*.x" becomes "x"), names under another listed name dropped. That is how dnsmasq's
/// address=/x/, Unbound's redirect zones and AdGuard's ||x^ work anyway, and LanCache's own generators
/// do the same.
/// </summary>
public sealed class DnsNames
{
    private readonly HashSet<string> _set;

    public DnsNames(IReadOnlyDictionary<string, string[]> lists)
    {
        var all = lists
            .SelectMany(l => l.Value.Select(d => (Service: l.Key, Name: d.Trim().TrimEnd('.').ToLowerInvariant())))
            .Select(x => (x.Service, Name: x.Name.StartsWith("*.") ? x.Name[2..] : x.Name))
            .Where(x => x.Name.Length > 0 && !x.Name.Contains('*') && !x.Name.Contains(' '))
            .ToArray();
        var names = all.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        bool Covered(string n)
        {
            for (var i = n.IndexOf('.'); i >= 0; i = n.IndexOf('.', i + 1))
                if (names.Contains(n[(i + 1)..])) return true;
            return false;
        }
        ByService = all
            .Where(x => !Covered(x.Name))
            .GroupBy(x => x.Service)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, (IReadOnlyList<string>)g.Select(x => x.Name).Distinct().Order(StringComparer.Ordinal).ToArray()))
            .Where(g => g.Item2.Count > 0)
            .ToArray();
        _set = ByService.SelectMany(s => s.Names).ToHashSet(StringComparer.Ordinal);
        Hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', _set.Order(StringComparer.Ordinal)))))[..16].ToLowerInvariant();
    }

    public static DnsNames From(CacheDomains domains) => new(domains.Lists);

    /// <summary>Per platform, sorted; a name appears once.</summary>
    public IReadOnlyList<(string Service, IReadOnlyList<string> Names)> ByService { get; }

    public int Count => _set.Count;

    /// <summary>Changes when the list does: the automatic setup writes again then.</summary>
    public string Hash { get; }

    /// <summary>The name or one of its parents is on the list.</summary>
    public bool Covers(string name)
    {
        name = name.TrimEnd('.').ToLowerInvariant();
        if (_set.Contains(name)) return true;
        for (var i = name.IndexOf('.'); i >= 0; i = name.IndexOf('.', i + 1))
            if (_set.Contains(name[(i + 1)..])) return true;
        return false;
    }
}

/// <summary>
/// Ready-made configurations for each DNS server, filled in with Gamestash's address. Every format answers
/// only the address of Gamestash's own kind (A for IPv4) and nothing for AAAA: a PC with IPv6 would otherwise
/// get the CDN's real IPv6 address and download past the cache (dnsmasq forwards AAAA unless the domain is
/// also marked local=, tested with dnsmasq 2.93).
/// </summary>
public static class DnsExports
{
    /// <summary>The files, as served under /dns/{file}.</summary>
    public static readonly Dictionary<string, (string Kind, string ContentType)> Files = new()
    {
        ["dnsmasq.conf"] = (DnsKinds.Dnsmasq, "text/plain"),
        ["pihole.conf"] = (DnsKinds.Pihole, "text/plain"),
        ["openwrt.sh"] = (DnsKinds.Openwrt, "text/x-shellscript"),
        ["unbound.conf"] = (DnsKinds.Unbound, "text/plain"),
        ["gamestash.rpz"] = (DnsKinds.Bind, "text/plain"),
        ["adguard.txt"] = (DnsKinds.Adguard, "text/plain"),
        ["lancache-dns.env"] = (DnsKinds.LancacheDns, "text/plain"),
        ["technitium.json"] = (DnsKinds.Technitium, "application/json"),
    };

    /// <summary>The file a kind's guide shows; Gamestash's own DNS needs none.</summary>
    public static string? FileOf(string kind) => kind switch
    {
        DnsKinds.Dnsmasq => "dnsmasq.conf",
        DnsKinds.Pihole => "pihole.conf",
        DnsKinds.Openwrt => "openwrt.sh",
        DnsKinds.Unbound => "unbound.conf",
        DnsKinds.Bind => "gamestash.rpz",
        DnsKinds.Adguard => "adguard.txt",
        DnsKinds.LancacheDns => "lancache-dns.env",
        DnsKinds.Technitium => "technitium.json",
        _ => null,
    };

    public const string Begin = "gamestash begin";
    public const string End = "gamestash end";
    private const int Ttl = 60;

    /// <param name="Serial">the RPZ zone's serial: it has to grow when the list changes (Unix time)</param>
    public sealed record Options(IPAddress Ip, string? FailoverName = null, IReadOnlyList<string>? Upstream = null, string? Stamp = null, uint Serial = 1, string? Source = null);

    public static string Render(string file, DnsNames names, Options o) => file switch
    {
        "dnsmasq.conf" or "pihole.conf" => Dnsmasq(names, o),
        "openwrt.sh" => Openwrt(names, o),
        "unbound.conf" => Unbound(names, o),
        "gamestash.rpz" => Rpz(names, o),
        "adguard.txt" => Adguard(names, o),
        "lancache-dns.env" => LancacheEnv(o),
        "technitium.json" => Technitium(o),
        _ => throw new ArgumentOutOfRangeException(nameof(file)),
    };

    private static bool V6(Options o) => o.Ip.AddressFamily == AddressFamily.InterNetworkV6;

    private static string Header(string comment, Options o, DnsNames names) =>
        $"{comment} Gamestash: game download domains → {o.Ip} ({names.Count} names from uklans/cache-domains{(o.Stamp is null ? "" : ", " + o.Stamp)})\n";

    /// <summary>dnsmasq lines, also Pi-hole's misc.dnsmasq_lines. local= keeps AAAA from being forwarded.</summary>
    public static IEnumerable<string> DnsmasqLines(DnsNames names, Options o)
    {
        foreach (var (service, list) in names.ByService)
        {
            yield return $"# {service}";
            foreach (var n in list)
            {
                yield return $"address=/{n}/{o.Ip}";
                yield return $"local=/{n}/";
            }
        }
    }

    private static string Dnsmasq(DnsNames names, Options o) =>
        Header("#", o, names) + string.Join('\n', DnsmasqLines(names, o)) + "\n";

    private static string Openwrt(DnsNames names, Options o)
    {
        // uci keeps the entries across reboots; the list of what was added makes the script safe to run again
        var sb = new StringBuilder("#!/bin/sh\n");
        sb.Append(Header("#", o, names));
        sb.Append($"# Run on the router: wget -qO- {o.Source ?? "http://<gamestash>:8080/dns/"}openwrt.sh | sh\n");
        sb.Append("set -e\nLIST=/etc/gamestash-dns.list\n");
        sb.Append("if [ -f \"$LIST\" ]; then\n  while read -r opt val; do uci -q del_list \"dhcp.@dnsmasq[0].$opt=$val\" || true; done < \"$LIST\"\nfi\n");
        sb.Append(": > \"$LIST\"\n");
        sb.Append("add() { uci add_list \"dhcp.@dnsmasq[0].$1=$2\"; echo \"$1 $2\" >> \"$LIST\"; }\n");
        foreach (var (_, list) in names.ByService)
            foreach (var n in list)
                // OpenWrt's dnsmasq.init treats 'local' as a single option (not a list), whereas 'server' is a list
                // and dnsmasq treats server=/domain/ (empty target) identically to local=/domain/ (blocks AAAA leaks).
                sb.Append($"add address '/{n}/{o.Ip}'\nadd server '/{n}/'\n");
        sb.Append("uci commit dhcp\n/etc/init.d/dnsmasq restart\necho \"Gamestash: $(wc -l < \"$LIST\") entries\"\n");
        return sb.ToString();
    }

    private static string Unbound(DnsNames names, Options o)
    {
        var sb = new StringBuilder(Header("#", o, names));
        sb.Append("server:\n");
        foreach (var (service, list) in names.ByService)
        {
            sb.Append($"  # {service}\n");
            foreach (var n in list)
            {
                sb.Append($"  local-zone: \"{n}.\" redirect\n");
                sb.Append($"  local-data: \"{n}. {Ttl} IN {(V6(o) ? "AAAA" : "A")} {o.Ip}\"\n");
            }
        }
        return sb.ToString();
    }

    private static string Rpz(DnsNames names, Options o)
    {
        var sb = new StringBuilder(Header(";", o, names));
        sb.Append($"$TTL {Ttl}\n@ IN SOA localhost. root.localhost. {o.Serial} 3600 600 86400 {Ttl}\n@ IN NS localhost.\n");
        var type = V6(o) ? "AAAA" : "A";
        foreach (var (service, list) in names.ByService)
        {
            sb.Append($"; {service}\n");
            foreach (var n in list)
                sb.Append($"{n} IN {type} {o.Ip}\n*.{n} IN {type} {o.Ip}\n");
        }
        return sb.ToString();
    }

    public static IEnumerable<string> AdguardRules(DnsNames names, Options o)
    {
        foreach (var (service, list) in names.ByService)
        {
            yield return $"! {service}";
            foreach (var n in list) yield return $"||{n}^$dnsrewrite={o.Ip}";
        }
    }

    private static string Adguard(DnsNames names, Options o) =>
        Header("!", o, names) + string.Join('\n', AdguardRules(names, o)) + "\n";

    private static string LancacheEnv(Options o) =>
        $"# Gamestash: environment for the lancachenet/lancache-dns container\nUSE_GENERIC_CACHE=true\nLANCACHE_IP={o.Ip}\nUPSTREAM_DNS={string.Join(' ', o.Upstream is { Count: > 0 } u ? u : ["1.1.1.1"])}\n";

    /// <summary>The part of the LanCache app's config Gamestash cares about (the rest stays as the app ships it).</summary>
    public static string Technitium(Options o)
    {
        var target = o.FailoverName is { Length: > 0 } f ? f : o.Ip.ToString();
        var fragment = new Dictionary<string, object>
        {
            ["lanCacheEnabled"] = true,
            ["globalCacheAddresses"] = new[] { target },
            ["cacheAddresses"] = new Dictionary<string, string[]>(),
        };
        if (o.FailoverName is { Length: > 0 }) fragment["fallbackOnCnameTargetNoAnswer"] = true;
        return JsonSerializer.Serialize(fragment, new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>
    /// Replaces the lines between our markers (or appends them). What else the admin keeps in that list stays
    /// as it is. Markers are comment lines in the target's own syntax.
    /// </summary>
    public static List<string> Merge(IEnumerable<string> existing, IEnumerable<string>? ours, string comment)
    {
        var begin = $"{comment} {Begin}";
        var end = $"{comment} {End}";
        var result = new List<string>();
        var inside = false;
        var placed = false;
        foreach (var line in existing)
        {
            var t = line.Trim();
            if (!inside && t == begin)
            {
                inside = true;
                if (ours is not null && !placed)
                {
                    result.Add(begin);
                    result.AddRange(ours);
                    result.Add(end);
                    placed = true;
                }
                continue;
            }
            if (inside)
            {
                if (t == end) inside = false;
                continue;
            }
            result.Add(line);
        }
        if (ours is not null && !placed)
        {
            result.Add(begin);
            result.AddRange(ours);
            result.Add(end);
        }
        return result;
    }
}
