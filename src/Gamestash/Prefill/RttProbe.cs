using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Gamestash.Prefill;

/// <summary>Measures the round-trip time to the internet.</summary>
public interface IRttProbe
{
    /// <summary>Milliseconds, or null when no answer came in time (counts as a full line).</summary>
    Task<double?> MeasureAsync(CancellationToken ct);

    /// <summary>Measures round-trip time together with the probed server identifier so baselines stay per server.</summary>
    async Task<(string Server, double? RttMs)> MeasureSampleAsync(CancellationToken ct) =>
        ("default", await MeasureAsync(ct));
}

/// <summary>
/// A tiny DNS question (the root zone's SOA, which every resolver has cached) to the upstream DNS servers
/// from the settings. Needs no ICMP, which a container often may not send; the answer is about 100 bytes
/// and comes back through the same modem queue as the downloads, so a filling line shows up right away.
/// </summary>
public sealed class DnsRttProbe(GamestashConfig config) : IRttProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(1500);
    private int _next;

    public async Task<double?> MeasureAsync(CancellationToken ct) => (await MeasureSampleAsync(ct)).RttMs;

    public async Task<(string Server, double? RttMs)> MeasureSampleAsync(CancellationToken ct)
    {
        if (config.UpstreamDns.Count == 0) return ("none", null);
        // the servers take turns, so one slow resolver doesn't decide alone
        var server = config.UpstreamDns[(int)((uint)Interlocked.Increment(ref _next) % (uint)config.UpstreamDns.Count)];
        if (!IPEndPoint.TryParse(server, out var ep)) return (server, null);
        if (ep.Port == 0) ep = new IPEndPoint(ep.Address, 53);

        using var socket = new Socket(ep.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        var id = (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue);
        var query = Query(id);
        var buffer = new byte[512];
        try
        {
            await socket.ConnectAsync(ep, timeout.Token);
            var watch = Stopwatch.StartNew();
            await socket.SendAsync(query, SocketFlags.None, timeout.Token);
            while (true)
            {
                var n = await socket.ReceiveAsync(buffer, SocketFlags.None, timeout.Token);
                // only the answer to this question counts (a late answer to an earlier one doesn't)
                if (n >= 12 && buffer[0] == id >> 8 && buffer[1] == (id & 0xff)) return (server, watch.Elapsed.TotalMilliseconds);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (server, null);
        }
        catch (SocketException)
        {
            return (server, null);
        }
    }

    /// <summary>A DNS query for ". SOA" with recursion desired.</summary>
    internal static byte[] Query(ushort id) =>
    [
        (byte)(id >> 8), (byte)id, 0x01, 0x00, // id, flags: RD
        0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // one question
        0x00, // root name
        0x00, 0x06, 0x00, 0x01, // SOA, IN
    ];
}
