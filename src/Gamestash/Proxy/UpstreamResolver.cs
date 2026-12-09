using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using DnsClient;

namespace Gamestash.Proxy;

/// <summary>Where the real server of a host is.</summary>
public interface IUpstreamResolver
{
    Task<IPEndPoint> ResolveAsync(string host, int port, CancellationToken ct);
}

/// <summary>
/// Resolves through public DNS servers, never through the system resolver: that one is the LanCache DNS,
/// which would answer with Gamestash's own address and send every download in a circle.
/// </summary>
public sealed class DnsUpstreamResolver : IUpstreamResolver
{
    private readonly LookupClient _dns;
    private readonly HashSet<IPAddress> _own;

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

    public async Task<IPEndPoint> ResolveAsync(string host, int port, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return Checked(literal, host, port);
        IDnsQueryResponse answer;
        try
        {
            answer = await _dns.QueryAsync(host, QueryType.A, cancellationToken: ct);
        }
        catch (Exception e) when (e is DnsResponseException or ArgumentException or FormatException)
        {
            // no DNS server answered, or the name can't be asked for: the same as no address
            throw new UpstreamException($"No address for {host}: {e.Message}");
        }
        var ip = answer.Answers.ARecords().Select(a => a.Address).FirstOrDefault()
            ?? throw new UpstreamException($"No address for {host}");
        return Checked(ip, host, port);
    }

    private IPEndPoint Checked(IPAddress ip, string host, int port)
    {
        var normalized = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        return _own.Contains(normalized) ? throw new UpstreamException($"{host} resolves to Gamestash itself") : new IPEndPoint(ip, port);
    }

    private static HashSet<IPAddress> OwnAddresses()
    {
        var set = new HashSet<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                        set.Add(a.Address);
        }
        catch (NetworkInformationException)
        {
            // without the list, the loop header still catches circles
        }
        return set;
    }
}

public sealed class UpstreamException(string message) : Exception(message);
