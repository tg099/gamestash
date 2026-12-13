using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using DnsClient;

namespace Gamestash.Proxy;

/// <summary>Where the real server of a host is.</summary>
public interface IUpstreamResolver
{
    Task<IPEndPoint> ResolveAsync(string host, int port, CancellationToken ct);

    /// <summary>All resolved addresses for multi-IP failover (default delegates to <see cref="ResolveAsync"/>).</summary>
    async Task<IReadOnlyList<IPEndPoint>> ResolveAllAsync(string host, int port, CancellationToken ct) =>
        [await ResolveAsync(host, port, ct)];
}

/// <summary>
/// Resolves through public DNS servers, never through the system resolver: that one is the LanCache DNS,
/// which would answer with Gamestash's own address and send every download in a circle.
/// </summary>
public sealed class DnsUpstreamResolver : IUpstreamResolver
{
    private readonly LookupClient _dns;
    private readonly HashSet<IPAddress> _own;
    private int _roundRobin;

    public DnsUpstreamResolver(GamestashConfig config)
    {
        var servers = config.UpstreamDns
            .Select(s => IPEndPoint.TryParse(s, out var ep) ? new NameServer(ep.Port == 0 ? new IPEndPoint(ep.Address, 53) : ep) : null)
            .OfType<NameServer>()
            .ToArray();
        if (servers.Length == 0) servers = GamestashConfig.DefaultDns.Select(s => new NameServer(IPAddress.Parse(s))).ToArray();
        _dns = new LookupClient(new LookupClientOptions(servers)
        {
            UseCache = true,
            Timeout = TimeSpan.FromSeconds(3),
            Retries = 2,
            ThrowDnsErrors = false,
        });
        _own = OwnAddresses();
    }

    public async Task<IPEndPoint> ResolveAsync(string host, int port, CancellationToken ct) =>
        (await ResolveAllAsync(host, port, ct))[0];

    public async Task<IReadOnlyList<IPEndPoint>> ResolveAllAsync(string host, int port, CancellationToken ct)
    {
        var clean = host.Length > 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
        if (IPAddress.TryParse(clean, out var literal)) return [Checked(literal, host, port)];

        var v4Task = QueryAsync(clean, QueryType.A, ct);
        var v6Task = QueryAsync(clean, QueryType.AAAA, ct);
        await Task.WhenAll(v4Task, v6Task);

        var v4 = v4Task.Result.Response?.Answers.ARecords().Select(a => a.Address).Distinct().ToList() ?? [];
        var v6 = v6Task.Result.Response?.Answers.AaaaRecords().Select(a => a.Address).Distinct().ToList() ?? [];
        if (v4.Count == 0 && v6.Count == 0)
        {
            var err = v4Task.Result.Error ?? v6Task.Result.Error;
            throw new UpstreamException(err is not null ? $"No address for {host}: {err}" : $"No address for {host}");
        }

        // rotate within each address family so retries & parallel connections spread across CDN edges,
        // keeping IPv4 ahead of IPv6 so IPv4-only Docker hosts don't stall on unreachable IPv6 first
        Rotate(v4, Interlocked.Increment(ref _roundRobin));
        Rotate(v6, Interlocked.Increment(ref _roundRobin));

        var valid = new List<IPEndPoint>(v4.Count + v6.Count);
        var sawBlocked = false;
        foreach (var ip in v4.Concat(v6))
        {
            if (IsBlocked(ip, _own))
            {
                sawBlocked = true;
                continue;
            }
            valid.Add(new IPEndPoint(ip, port));
        }
        if (valid.Count == 0)
            throw new UpstreamException(sawBlocked ? $"{host} resolves to Gamestash itself" : $"No address for {host}");
        return valid;
    }

    private async Task<(IDnsQueryResponse? Response, string? Error)> QueryAsync(string host, QueryType type, CancellationToken ct)
    {
        try
        {
            return (await _dns.QueryAsync(host, type, cancellationToken: ct), null);
        }
        catch (Exception e) when (e is DnsResponseException or ArgumentException or FormatException)
        {
            return (null, e.Message);
        }
    }

    private static void Rotate(List<IPAddress> list, int offset)
    {
        if (list.Count <= 1) return;
        var shift = (offset & int.MaxValue) % list.Count;
        if (shift == 0) return;
        list.Reverse(0, shift);
        list.Reverse(shift, list.Count - shift);
        list.Reverse();
    }

    private IPEndPoint Checked(IPAddress ip, string host, int port) =>
        IsBlocked(ip, _own) ? throw new UpstreamException($"{host} resolves to Gamestash itself") : new IPEndPoint(ip, port);

    internal static bool IsBlocked(IPAddress ip, IReadOnlySet<IPAddress> own)
    {
        var normalized = Normalize(ip);
        return IPAddress.IsLoopback(normalized)
            || normalized.Equals(IPAddress.Any)
            || normalized.Equals(IPAddress.IPv6Any)
            || own.Contains(normalized);
    }

    private static IPAddress Normalize(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) return ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.ScopeId != 0)
            return new IPAddress(ip.GetAddressBytes());
        return ip;
    }

    private static HashSet<IPAddress> OwnAddresses()
    {
        var set = new HashSet<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                        set.Add(Normalize(a.Address));
        }
        catch (NetworkInformationException)
        {
            // without the list, loopback/unspecified checks and the loop header still catch circles
        }
        return set;
    }
}

public sealed class UpstreamException(string message) : Exception(message);
