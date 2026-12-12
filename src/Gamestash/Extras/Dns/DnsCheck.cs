using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using DnsClient;
using DnsClient.Protocol;
using Gamestash.Data;
using Gamestash.Proxy;
using Gamestash.Web;

namespace Gamestash.Extras.Dns;

/// <summary>
/// What the admin entered last time: the DNS server, Gamestash's address (also what the exports and Gamestash's
/// own DNS answer with), the kind of DNS server and the API access for the automatic setup. Tokens and
/// passwords are secrets, only shown masked; the Pi-hole and AdGuard passwords are stored encrypted.
/// </summary>
public sealed record DnsCheckSettings(
    string DnsServer = "",
    string GamestashIp = "",
    string FailoverName = "",
    string TechnitiumUrl = "",
    string? TechnitiumToken = null,
    string Kind = "",
    string PiholeUrl = "",
    string? PiholePassword = null,
    string AdguardUrl = "",
    string AdguardUser = "",
    string? AdguardPassword = null)
{
    public const string Key = "extras.dnscheck";
}

public enum DnsQuery { A, Txt, Aaaa }

/// <summary>A DNS answer reduced to what the check looks at.</summary>
public sealed record DnsAnswer(bool Responded, string Rcode, IReadOnlyList<string> Addresses, IReadOnlyList<string> Cnames, IReadOnlyList<string> Texts)
{
    public static readonly DnsAnswer Silent = new(false, "timeout", [], [], []);
}

/// <summary>Asks one DNS server directly (not the system resolver, not a cache).</summary>
public interface IDnsProbe
{
    Task<DnsAnswer> QueryAsync(IPEndPoint server, string name, DnsQuery type, CancellationToken ct);

    /// <summary>The server's own version text (version.bind, class CHAOS), where it tells.</summary>
    Task<string?> VersionAsync(IPEndPoint server, CancellationToken ct);
}

public sealed class DnsClientProbe : IDnsProbe
{
    private readonly ConcurrentDictionary<IPEndPoint, LookupClient> _clients = new();

    private LookupClient Client(IPEndPoint server) => _clients.GetOrAdd(server, s => new LookupClient(new LookupClientOptions(new NameServer(s))
        {
            UseCache = false,
            Timeout = TimeSpan.FromSeconds(2),
            Retries = 1,
            ThrowDnsErrors = false,
            ContinueOnDnsError = false,
            UseTcpFallback = true,
        }));

    public async Task<DnsAnswer> QueryAsync(IPEndPoint server, string name, DnsQuery type, CancellationToken ct)
    {
        try
        {
            var r = await Client(server).QueryAsync(name, type switch { DnsQuery.Txt => QueryType.TXT, DnsQuery.Aaaa => QueryType.AAAA, _ => QueryType.A }, cancellationToken: ct);
            return new DnsAnswer(
                true,
                r.Header.ResponseCode.ToString(),
                type == DnsQuery.Aaaa
                    ? r.Answers.AaaaRecords().Select(a => a.Address.ToString()).Distinct().ToArray()
                    : r.Answers.ARecords().Select(a => a.Address.ToString()).Distinct().ToArray(),
                r.Answers.CnameRecords().Select(c => c.CanonicalName.Value.TrimEnd('.')).ToArray(),
                r.Answers.TxtRecords().Select(t => string.Concat(t.Text)).ToArray());
        }
        catch (DnsResponseException)
        {
            return DnsAnswer.Silent;
        }
    }

    public async Task<string?> VersionAsync(IPEndPoint server, CancellationToken ct)
    {
        try
        {
            var r = await Client(server).QueryAsync(new DnsQuestion("version.bind", QueryType.TXT, QueryClass.CH), ct);
            return r.Answers.TxtRecords().Select(t => string.Concat(t.Text)).FirstOrDefault(t => t.Length > 0);
        }
        catch (DnsResponseException)
        {
            return null;
        }
    }
}

/// <summary>
/// "Does the DNS work?": asks the LanCache DNS (Technitium) for typical download domains of every platform
/// and checks that it answers with Gamestash's address, checks the fail-safe record from docs/unraid.md and,
/// with an API token, reads the LanCache app's settings in Technitium.
/// </summary>
public sealed partial class DnsCheck(CacheDomains domains, IDnsProbe probe, IHttpClientFactory http, Settings settings, TimeProvider time)
{
    public const string ClientName = "extras.technitium";
    public const string SteamName = "lancache.steamcontent.com";

    /// <summary>Domains people actually download from, where the list has them (wildcards included).</summary>
    private static readonly Dictionary<string, string[]> Typical = new()
    {
        ["steam"] = ["lancache.steamcontent.com", "cache1-fra1.steamcontent.com"],
        ["blizzard"] = ["level3.blizzard.com", "us.cdn.blizzard.com"],
        ["epicgames"] = ["download.epicgames.com", "fastly-download.epicgames.com"],
        ["origin"] = ["origin-a.akamaihd.net", "lvlt.cdn.ea.com"],
        ["riot"] = ["l3cdn.riotgames.com", "lol.dyn.riotcdn.net"],
        ["uplay"] = ["uplaypc-s-ubisoft.cdn.ubi.com", "ubisoftconnect.cdn.ubi.com"],
        ["wsus"] = ["tlu.dl.delivery.mp.microsoft.com", "dl.delivery.mp.microsoft.com"],
        ["xboxlive"] = ["assets1.xboxlive.com", "xvcf1.xboxlive.com"],
        ["sony"] = ["gs2.ww.prod.dl.playstation.net", "gst.prod.dl.playstation.net"],
        ["nintendo"] = ["atum.hac.lp1.d4c.nintendo.net", "ccs.cdn.c.shop.nintendowifi.net"],
        ["rockstar"] = ["patches.rockstargames.com"],
        ["wargaming"] = ["dl-wot-ak.wargaming.net"],
    };

    // LanCache's own test names, not a platform anyone downloads from
    private static readonly HashSet<string> Skip = ["test"];

    public DnsCheckSettings Saved => settings.Get<DnsCheckSettings>(DnsCheckSettings.Key) ?? new DnsCheckSettings();

    public void Save(DnsCheckSettings s) => settings.Set(DnsCheckSettings.Key, s);

    /// <summary>Up to two names per platform to ask for; for "*.x" entries a typical or made-up subdomain.</summary>
    public IReadOnlyList<(string Service, string[] Names)> Samples()
    {
        var list = new List<(string, string[])>();
        foreach (var (service, entries) in domains.Lists.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (Skip.Contains(service) || entries.Length == 0) continue;
            var names = new List<string>();
            if (Typical.TryGetValue(service, out var typical))
                names.AddRange(typical.Where(n => domains.ServiceOf(n) == service));
            foreach (var e in entries.Where(e => !e.StartsWith("*.")))
                if (names.Count < 2 && !names.Contains(e)) names.Add(e);
            foreach (var e in entries.Where(e => e.StartsWith("*.")))
                if (names.Count < 1) names.Add("lancache-check." + e[2..]);
            list.Add((service, names.Take(2).ToArray()));
        }
        return list;
    }

    /// <param name="Ipv6">the providers' IPv6 addresses the DNS also hands out: PCs with IPv6 download past the cache</param>
    public sealed record DomainResult(string Name, string Status, IReadOnlyList<string> Addresses, IReadOnlyList<string> Cnames, IReadOnlyList<string>? Ipv6 = null);

    public sealed record PlatformResult(string Service, string Status, IReadOnlyList<DomainResult> Domains);

    public sealed record FailoverResult(string Name, string Status, IReadOnlyList<string> Addresses, string? Health, string? FailureReason, string? Txt);

    public sealed record TechnitiumResult(string? Error, string? Detail, string? App, bool? LanCacheEnabled, IReadOnlyList<string>? GlobalCacheAddresses,
        IReadOnlyDictionary<string, string[]>? CacheAddresses, bool? FallbackOnCnameTargetNoAnswer, IReadOnlyList<string>? DisabledCaches, IReadOnlyList<string>? EnabledCaches);

    public sealed record Result(long CheckedAt, string Server, string GamestashIp, bool Reachable, DomainResult Steam,
        IReadOnlyList<PlatformResult> Platforms, FailoverResult? Failover, TechnitiumResult? Technitium, string Kind = "");

    /// <summary>How one answer compares with Gamestash's address.</summary>
    public static string Judge(DnsAnswer a, string ours, string? failover = null)
    {
        if (!a.Responded) return "no_answer";
        if (a.Addresses.Contains(ours)) return "ok";
        if (a.Addresses.Count > 0) return "elsewhere";
        // a CNAME to the cache name that ends without an address: Gamestash is down and the fallback is off.
        // A public CDN's CNAME chain without an IPv4 address is just somewhere else.
        if (a.Cnames.Count > 0)
            return string.IsNullOrEmpty(failover) || a.Cnames.Contains(failover, StringComparer.OrdinalIgnoreCase) ? "cname_only" : "elsewhere";
        return "missing";
    }

    /// <summary>One verdict per platform: all fine, some fine, or the most telling problem.</summary>
    public static string Combine(IReadOnlyList<string> statuses)
    {
        if (statuses.Count > 0 && statuses.All(s => s == "ok")) return "ok";
        // right over IPv4, but IPv6 goes past: one fix for all of them
        if (statuses.Count > 0 && statuses.All(s => s is "ok" or "ipv6")) return "ipv6";
        if (statuses.Contains("ok")) return "partial";
        foreach (var s in new[] { "elsewhere", "ipv6", "cname_only", "missing", "no_answer" })
            if (statuses.Contains(s)) return s;
        return "missing";
    }

    [GeneratedRegex(@"healthStatus=(\w+);(?:\s*failureReason=([^;]*);)?", RegexOptions.IgnoreCase)]
    private static partial Regex HealthText();

    /// <summary>Reads the Failover app's TXT status ("…; healthStatus=Healthy;") for our address.</summary>
    public static (string? Health, string? Reason, string? Txt) Health(IReadOnlyList<string> texts, string ours)
    {
        var status = texts.Where(t => t.Contains("app=failover", StringComparison.OrdinalIgnoreCase)).ToArray();
        var mine = status.FirstOrDefault(t => t.Contains($"address={ours};", StringComparison.OrdinalIgnoreCase)) ?? status.FirstOrDefault();
        if (mine is null) return (null, null, texts.FirstOrDefault());
        var m = HealthText().Match(mine);
        return m.Success ? (m.Groups[1].Value, m.Groups[2].Success ? m.Groups[2].Value.Trim() : null, mine) : (null, null, mine);
    }

    public static IPEndPoint ParseServer(string s)
    {
        s = s.Trim();
        // "192.168.1.2", "192.168.1.2:5353", "fd00::2", "[fd00::2]:5353"
        if (IPEndPoint.TryParse(s, out var ep)) return ep.Port == 0 ? new IPEndPoint(ep.Address, 53) : ep;
        throw ApiException.BadRequest("extras_dns_server");
    }

    public async Task<Result> RunAsync(DnsCheckSettings s, CancellationToken ct)
    {
        var server = ParseServer(s.DnsServer);
        if (!IPAddress.TryParse(s.GamestashIp.Trim(), out var ip)) throw ApiException.BadRequest("extras_dns_ip");
        var ours = ip.ToString();
        var now = time.GetUtcNow().ToUnixTimeSeconds();

        var primary = ip.AddressFamily == AddressFamily.InterNetworkV6 ? DnsQuery.Aaaa : DnsQuery.A;
        var steamAnswer = await probe.QueryAsync(server, SteamName, primary, ct);
        var fname = s.FailoverName.Trim().TrimEnd('.');
        var mine = OwnAddresses();
        mine.Add(ours);
        async Task<DomainResult> Judged(string name, DnsAnswer a)
        {
            var status = Judge(a, ours, fname);
            if (status != "ok") return new DomainResult(name, status, a.Addresses, a.Cnames);
            if (primary != DnsQuery.A) return new DomainResult(name, "ok", a.Addresses, a.Cnames);
            var v6 = await probe.QueryAsync(server, name, DnsQuery.Aaaa, ct);
            var leaks = v6.Addresses.Where(x => !mine.Contains(x)).ToArray();
            return new DomainResult(name, leaks.Length > 0 ? "ipv6" : "ok", a.Addresses, a.Cnames, leaks);
        }
        var steam = await Judged(SteamName, steamAnswer);
        var technitium = s.TechnitiumToken is { Length: > 0 } && (s.Kind is "" or DnsKinds.Technitium) ? ReadTechnitiumAsync(s, server, ct) : null;
        if (!steamAnswer.Responded)
            return new Result(now, s.DnsServer, ours, false, steam, [], null, technitium is null ? null : await technitium, s.Kind);

        using var gate = new SemaphoreSlim(8);
        async Task<DomainResult> Ask(string name)
        {
            await gate.WaitAsync(ct);
            try
            {
                if (name == SteamName) return steam;
                return await Judged(name, await probe.QueryAsync(server, name, primary, ct));
            }
            finally
            {
                gate.Release();
            }
        }

        var platforms = await Task.WhenAll(Samples().Select(async p =>
        {
            var results = await Task.WhenAll(p.Names.Select(Ask));
            return new PlatformResult(p.Service, Combine(results.Select(r => r.Status).ToArray()), results);
        }));

        FailoverResult? failover = null;
        if (fname.Length > 0)
        {
            var a = await probe.QueryAsync(server, fname, primary, ct);
            var txt = await probe.QueryAsync(server, fname, DnsQuery.Txt, ct);
            var (health, reason, text) = Health(txt.Texts, ours);
            failover = new FailoverResult(fname, Judge(a, ours), a.Addresses, health, reason, text);
        }

        // the most important platforms first, then by name
        var order = platforms
            .OrderBy(p => p.Service == "steam" ? 0 : Typical.ContainsKey(p.Service) ? 1 : 2)
            .ThenBy(p => p.Service, StringComparer.Ordinal)
            .ToArray();
        return new Result(now, s.DnsServer, ours, true, steam, order, failover, technitium is null ? null : await technitium, s.Kind);
    }

    // ------------------------------------------------------------------ Technitium API (optional)
    public static string TechnitiumBase(DnsCheckSettings s, IPEndPoint server)
    {
        var raw = s.TechnitiumUrl.Trim() is { Length: > 0 } u
            ? u
            : $"http://{(server.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{server.Address}]" : server.Address.ToString())}:5380";
        return DnsApply.NormalizeBaseUrl(raw) ?? raw.TrimEnd('/');
    }

    private async Task<TechnitiumResult> ReadTechnitiumAsync(DnsCheckSettings s, IPEndPoint server, CancellationToken ct)
    {
        var baseUrl = TechnitiumBase(s, server);
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var root) || root.Scheme is not ("http" or "https"))
            return Failed("url", null);
        var api = new TechnitiumApi(http.CreateClient(ClientName), baseUrl, s.TechnitiumToken!);
        try
        {
            using var list = await api.CallAsync("apps/list", [], ct);
            var names = list.RootElement.GetProperty("response").GetProperty("apps").EnumerateArray()
                .Select(a => a.GetProperty("name").GetString() ?? "").ToArray();
            var app = names.FirstOrDefault(n => n.Contains("lancache", StringComparison.OrdinalIgnoreCase));
            if (app is null) return Failed("app_missing", string.Join(", ", names));

            using var cfg = await api.CallAsync("apps/config/get", [("name", app)], ct);
            var text = cfg.RootElement.GetProperty("response").GetProperty("config").GetString();
            return ParseLanCacheConfig(app, text);
        }
        catch (TechnitiumApi.Failure f)
        {
            return Failed(f.Code, f.Detail);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) throw;
            return Failed(e is TaskCanceledException ? "timeout" : e is HttpRequestException ? "unreachable" : "response", e.Message);
        }
    }

    private static TechnitiumResult Failed(string code, string? detail) => new(code, detail, null, null, null, null, null, null, null);

    /// <summary>The LanCache app's JSON config (ruifung/LANCache-TDNSApp), the parts that matter for Gamestash.</summary>
    public static TechnitiumResult ParseLanCacheConfig(string app, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Failed("config_empty", app);
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var r = doc.RootElement;
        static string[]? Strings(JsonElement r, string name) =>
            r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                : null;
        static bool? Bool(JsonElement r, string name) =>
            r.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
        Dictionary<string, string[]>? perType = null;
        if (r.TryGetProperty("cacheAddresses", out var ca) && ca.ValueKind == JsonValueKind.Object)
            perType = ca.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.Array
                ? p.Value.EnumerateArray().Select(x => x.GetString() ?? "").ToArray()
                : []);
        return new TechnitiumResult(null, null, app, Bool(r, "lanCacheEnabled"), Strings(r, "globalCacheAddresses"), perType,
            Bool(r, "fallbackOnCnameTargetNoAnswer"), Strings(r, "disabledCaches"), Strings(r, "enabledCaches"));
    }

    // ------------------------------------------------------------------ guesses for the form
    /// <summary>Every address of this machine, so its own IPv6 doesn't count as going past the cache.</summary>
    public static HashSet<string> OwnAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address.ToString())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (NetworkInformationException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>This machine's LAN address: on Unraid with br0 the container has its own, the one PCs reach.</summary>
    public static string? GuessOwnIp()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .OrderBy(Rank)
                .Select(a => a.ToString())
                .FirstOrDefault();
        }
        catch (NetworkInformationException)
        {
            return null;
        }

        static int Rank(IPAddress a)
        {
            var b = a.GetAddressBytes();
            if (b[0] == 192 && b[1] == 168) return 0;
            if (b[0] == 10) return 1;
            if (b[0] == 172 && b[1] == 17) return 4; // Docker's own bridge: PCs can't reach it
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return 2;
            if (b[0] == 169 && b[1] == 254) return 5;
            return 3;
        }
    }

    /// <summary>The DNS server this machine uses, which in the home network is usually Technitium.</summary>
    public static string? GuessDnsServer()
    {
        try
        {
            return NameServer.ResolveNameServers(skipIPv6SiteLocal: true, fallbackToGooglePublicDns: false)
                .Select(n => IPAddress.TryParse(n.Address, out var a) ? a : IPAddress.Loopback)
                // 127.0.0.11 is Docker's embedded resolver, not the one that answers for the home
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .Select(a => a.ToString())
                .FirstOrDefault();
        }
        catch (Exception e) when (e is InvalidOperationException or NetworkInformationException or IOException)
        {
            return null;
        }
    }
}
