using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Gamestash.Data;
using Gamestash.Proxy;

namespace Gamestash.Extras.Dns;

/// <summary>Gamestash's own DNS server: off unless an admin switches it on.</summary>
/// <param name="Forwarders">where every other name goes, comma separated; empty: the upstream DNS (GAMESTASH_UPSTREAM_DNS)</param>
public sealed record DnsServerSettings(bool Enabled = false, string Forwarders = "")
{
    public const string Key = "extras.dnsserver";
}

/// <summary>The bits of a DNS query the server looks at.</summary>
public readonly record struct WireQuestion(ushort Id, bool Recursion, string Name, ushort Type, ushort Class, int QuestionEnd);

/// <summary>Reads queries and writes answers in DNS wire format (RFC 1035), only as far as a forwarder needs it.</summary>
public static class DnsWire
{
    public const ushort A = 1, Cname = 5, Aaaa = 28, Any = 255, In = 1;
    public const byte NoError = 0, FormErr = 1, ServFail = 2, NotImp = 4, Refused = 5;

    public static WireQuestion? Parse(ReadOnlySpan<byte> m)
    {
        if (m.Length < 12) return null;
        var flags = BinaryPrimitives.ReadUInt16BigEndian(m[2..]);
        // answers and anything but a standard query (NOTIFY, UPDATE …) are not ours to handle
        if ((flags & 0x8000) != 0 || ((flags >> 11) & 0xF) != 0) return null;
        if (BinaryPrimitives.ReadUInt16BigEndian(m[4..]) != 1) return null;
        var sb = new StringBuilder();
        var i = 12;
        while (true)
        {
            if (i >= m.Length) return null;
            int len = m[i++];
            if (len == 0) break;
            // no compression pointers in a question; labels are at most 63 bytes
            if (len > 63 || i + len > m.Length) return null;
            if (sb.Length > 0) sb.Append('.');
            foreach (var b in m.Slice(i, len)) sb.Append(b is >= (byte)'A' and <= (byte)'Z' ? (char)(b + 32) : (char)b);
            i += len;
            if (sb.Length > 253) return null;
        }
        if (i + 4 > m.Length) return null;
        return new WireQuestion(
            BinaryPrimitives.ReadUInt16BigEndian(m),
            (flags & 0x0100) != 0,
            sb.ToString(),
            BinaryPrimitives.ReadUInt16BigEndian(m[i..]),
            BinaryPrimitives.ReadUInt16BigEndian(m[(i + 2)..]),
            i + 4);
    }

    /// <summary>The query's id and flags with an error code; the question is repeated when it could be read.</summary>
    public static byte[] Error(ReadOnlySpan<byte> query, byte rcode)
    {
        var q = Parse(query);
        var len = q is { } x ? x.QuestionEnd : 12;
        var r = new byte[Math.Max(12, Math.Min(len, query.Length))];
        query[..Math.Min(r.Length, query.Length)].CopyTo(r);
        var rd = query.Length >= 3 ? query[2] & 0x01 : 0;
        r[2] = (byte)(0x80 | rd);
        r[3] = (byte)(0x80 | rcode);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(4), (ushort)(q is null ? 0 : 1));
        r.AsSpan(6, 6).Clear();
        return r;
    }

    /// <summary>An authoritative answer with Gamestash's address, or none (NODATA) when the type doesn't fit.</summary>
    public static byte[] Answer(ReadOnlySpan<byte> query, WireQuestion q, IPAddress? address, uint ttl)
    {
        var bytes = address?.GetAddressBytes();
        var type = bytes?.Length == 16 ? Aaaa : A;
        var fits = bytes is not null && (q.Type == type || q.Type == Any);
        var r = new byte[q.QuestionEnd + (fits ? 12 + bytes!.Length : 0)];
        query[..q.QuestionEnd].CopyTo(r);
        r[2] = (byte)(0x80 | 0x04 | (q.Recursion ? 0x01 : 0)); // QR, AA, RD as asked
        r[3] = 0x80; // RA, NOERROR
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(6), (ushort)(fits ? 1 : 0));
        r.AsSpan(8, 4).Clear();
        if (!fits) return r;
        var a = r.AsSpan(q.QuestionEnd);
        BinaryPrimitives.WriteUInt16BigEndian(a, 0xC00C); // the name from the question
        BinaryPrimitives.WriteUInt16BigEndian(a[2..], type);
        BinaryPrimitives.WriteUInt16BigEndian(a[4..], In);
        BinaryPrimitives.WriteUInt32BigEndian(a[6..], ttl);
        BinaryPrimitives.WriteUInt16BigEndian(a[10..], (ushort)bytes!.Length);
        bytes.CopyTo(a[12..]);
        return r;
    }
}

/// <summary>Sends a query on to another DNS server as it came and returns its answer as it is.</summary>
public interface IDnsForwarder
{
    Task<byte[]?> ForwardAsync(ReadOnlyMemory<byte> query, bool tcp, IReadOnlyList<IPEndPoint> servers, CancellationToken ct);
}

public sealed class SocketForwarder : IDnsForwarder
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2.5);

    public async Task<byte[]?> ForwardAsync(ReadOnlyMemory<byte> query, bool tcp, IReadOnlyList<IPEndPoint> servers, CancellationToken ct)
    {
        foreach (var server in servers)
        {
            // a query that came over TCP goes on over TCP; routers that can't do that get it over UDP
            foreach (var overTcp in tcp ? new[] { true, false } : [false])
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(Timeout);
                try
                {
                    var answer = overTcp ? await TcpAsync(server, query, cts.Token) : await UdpAsync(server, query, cts.Token);
                    if (answer is { Length: >= 12 } && answer[0] == query.Span[0] && answer[1] == query.Span[1]) return answer;
                }
                catch (Exception e) when (e is SocketException or OperationCanceledException or IOException)
                {
                    if (ct.IsCancellationRequested) throw;
                    // over UDP, or the next server
                }
            }
        }
        return null;
    }

    private static async Task<byte[]?> UdpAsync(IPEndPoint server, ReadOnlyMemory<byte> query, CancellationToken ct)
    {
        using var s = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        await s.ConnectAsync(server, ct);
        await s.SendAsync(query, SocketFlags.None, ct);
        var buffer = new byte[4096];
        var n = await s.ReceiveAsync(buffer, SocketFlags.None, ct);
        return buffer[..n];
    }

    private static async Task<byte[]?> TcpAsync(IPEndPoint server, ReadOnlyMemory<byte> query, CancellationToken ct)
    {
        using var s = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await s.ConnectAsync(server, ct);
        await using var stream = new NetworkStream(s, ownsSocket: false);
        var len = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)query.Length);
        await stream.WriteAsync(len, ct);
        await stream.WriteAsync(query, ct);
        await stream.ReadExactlyAsync(len, ct);
        var answer = new byte[BinaryPrimitives.ReadUInt16BigEndian(len)];
        await stream.ReadExactlyAsync(answer, ct);
        return answer;
    }
}

/// <summary>
/// What the server answers: game download names get Gamestash's address while the cache works, everything
/// else (and the game names while it doesn't) goes to the forwarders unchanged.
/// </summary>
public sealed class DnsResponder(IDnsForwarder forwarder)
{
    public const uint Ttl = 60;

    public sealed record Setup(DnsNames Names, IPAddress? Ours, bool Healthy, IReadOnlyList<IPEndPoint> Forwarders);

    public enum Outcome { Local, Forwarded, Failed, Refused, Invalid }

    public async Task<(byte[]? Answer, Outcome Outcome, string? Name)> HandleAsync(ReadOnlyMemory<byte> query, IPAddress client, bool tcp, Setup s, CancellationToken ct)
    {
        // Never answer a packet that is already a DNS response (QR=1): avoids UDP reflection loops
        if (query.Length >= 12 && (query.Span[2] & 0x80) != 0)
            return (null, Outcome.Invalid, null);
        if (DnsWire.Parse(query.Span) is not { } q)
            return query.Length >= 12 ? (DnsWire.Error(query.Span, DnsWire.FormErr), Outcome.Invalid, null) : (null, Outcome.Invalid, null);

        if (q.Class == DnsWire.In && s.Ours is not null && s.Healthy && s.Names.Covers(q.Name))
            return (DnsWire.Answer(query.Span, q, s.Ours, Ttl), Outcome.Local, q.Name);

        // a forwarder asking us: it forwards to Gamestash, and Gamestash forwards to it
        var c = client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client;
        if (s.Forwarders.Any(f => (f.Address.IsIPv4MappedToIPv6 ? f.Address.MapToIPv4() : f.Address).Equals(c)))
            return (DnsWire.Error(query.Span, DnsWire.Refused), Outcome.Refused, q.Name);

        var answer = await forwarder.ForwardAsync(query, tcp, s.Forwarders, ct);
        return answer is null ? (DnsWire.Error(query.Span, DnsWire.ServFail), Outcome.Failed, q.Name) : (answer, Outcome.Forwarded, q.Name);
    }
}

/// <summary>
/// Listens on port 53 (GAMESTASH_DNS_PORT), UDP and TCP, while the admin has it switched on. For homes
/// without a DNS server of their own: the router hands out Gamestash's address as DNS.
/// </summary>
public sealed class GamestashDns(
    GamestashConfig config,
    Settings settings,
    CacheDomains domains,
    CacheStore store,
    DnsResponder responder,
    ILogger<GamestashDns> log) : BackgroundService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _run;
    private Task _listening = Task.CompletedTask;
    private sealed record CachedNames(IReadOnlyDictionary<string, string[]> Lists, DnsNames Names);
    private volatile CachedNames? _cachedNames;
    private readonly ConcurrentDictionary<string, long> _clients = new();
    private long _local, _forwarded, _failed, _refused;
    private long _loopWarned;

    public DnsServerSettings Saved => settings.Get<DnsServerSettings>(DnsServerSettings.Key) ?? new DnsServerSettings();

    public sealed record Status(bool Enabled, bool Listening, int Port, string? Error, IReadOnlyList<string> Forwarders, string? Address,
        long Local, long Forwarded, long Failed, long Refused, int Clients, IReadOnlyList<string> RecentClients);

    private volatile string? _error;
    private volatile bool _up;

    public Status Now()
    {
        var s = Saved;
        var cutoff = DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeSeconds();
        var recent = _clients.Where(c => c.Value >= cutoff).OrderByDescending(c => c.Value).Select(c => c.Key).ToArray();
        return new Status(s.Enabled, _up, config.DnsPort, _error, Forwarders(s).Select(f => f.ToString()).ToArray(), OurAddress()?.ToString(),
            Interlocked.Read(ref _local), Interlocked.Read(ref _forwarded), Interlocked.Read(ref _failed), Interlocked.Read(ref _refused),
            recent.Length, recent.Take(20).ToArray());
    }

    public IReadOnlyList<IPEndPoint> Forwarders(DnsServerSettings s)
    {
        var list = (s.Forwarders.Trim().Length > 0 ? s.Forwarders.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries) : config.UpstreamDns)
            .Select(x => IPEndPoint.TryParse(x.Trim(), out var ep) ? (ep.Port == 0 ? new IPEndPoint(ep.Address, 53) : ep) : null)
            .OfType<IPEndPoint>()
            .ToArray();
        return list;
    }

    /// <summary>The address entered in the DNS check, else the guessed one.</summary>
    public IPAddress? OurAddress()
    {
        var saved = settings.Get<DnsCheckSettings>(DnsCheckSettings.Key)?.GamestashIp;
        return IPAddress.TryParse(saved?.Trim(), out var ip) ? ip : IPAddress.TryParse(DnsCheck.GuessOwnIp(), out ip) ? ip : null;
    }

    public async Task SaveAsync(DnsServerSettings s, CancellationToken ct)
    {
        settings.Set(DnsServerSettings.Key, s);
        await ApplyAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ApplyAsync(stoppingToken);
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            await StopListeningAsync();
        }
    }

    /// <summary>Starts or stops the listeners to match the settings.</summary>
    public async Task ApplyAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await StopListeningAsync();
            _error = null;
            _setup = null;
            if (!Saved.Enabled || config.DnsPort <= 0) return;
            Socket udp, tcp;
            try
            {
                (udp, tcp) = Bind(config.DnsPort);
            }
            catch (SocketException e)
            {
                _error = e.SocketErrorCode switch
                {
                    SocketError.AddressAlreadyInUse => "in_use",
                    SocketError.AccessDenied => "denied",
                    _ => "socket",
                };
                log.LogWarning("Gamestash DNS can't listen on port {Port}: {Message}", config.DnsPort, e.Message);
                return;
            }
            _run = new CancellationTokenSource();
            _up = true;
            log.LogInformation("Gamestash DNS listening on port {Port} (UDP and TCP)", config.DnsPort);
            var token = _run.Token;
            _listening = Task.WhenAll(UdpLoop(udp, token), TcpLoop(tcp, token));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopListeningAsync()
    {
        if (_run is null) return;
        try
        {
            await _run.CancelAsync();
            await _listening;
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
        catch (Exception e)
        {
            // whatever ended the listeners, they are gone: switching on again must still work
            log.LogWarning(e, "Gamestash DNS stopped with an error");
        }
        finally
        {
            _run.Dispose();
            _run = null;
            _up = false;
        }
    }

    /// <summary>Both families where the container has IPv6, else IPv4 only.</summary>
    private static (Socket Udp, Socket Tcp) Bind(int port)
    {
        Socket Make(SocketType type, ProtocolType proto)
        {
            try
            {
                var s = new Socket(AddressFamily.InterNetworkV6, type, proto) { DualMode = true };
                try
                {
                    s.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                    return s;
                }
                catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressFamilyNotSupported or SocketError.AddressNotAvailable)
                {
                    s.Dispose();
                }
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressFamilyNotSupported or SocketError.ProtocolNotSupported)
            {
            }
            var v4 = new Socket(AddressFamily.InterNetwork, type, proto);
            v4.Bind(new IPEndPoint(IPAddress.Any, port));
            return v4;
        }
        var udp = Make(SocketType.Dgram, ProtocolType.Udp);
        try
        {
            var tcp = Make(SocketType.Stream, ProtocolType.Tcp);
            tcp.Listen(64);
            return (udp, tcp);
        }
        catch
        {
            udp.Dispose();
            throw;
        }
    }

    private sealed record CachedSetup(long At, DnsResponder.Setup Setup);

    private volatile CachedSetup? _setup;

    /// <summary>
    /// What the answers go by, read again every two seconds rather than for every query. If reading fails
    /// (the database busy for a moment), the last setup keeps answering: the home network's names must not.
    /// </summary>
    internal DnsResponder.Setup Current()
    {
        var now = Environment.TickCount64;
        if (_setup is { } cached && now - cached.At < 2000) return cached.Setup;
        try
        {
            // the list only changes once a week: computed again when it does
            var lists = domains.Lists;
            var cachedNames = _cachedNames;
            DnsNames names;
            if (cachedNames is not null && ReferenceEquals(cachedNames.Lists, lists))
            {
                names = cachedNames.Names;
            }
            else
            {
                names = new DnsNames(lists);
                _cachedNames = new CachedNames(lists, names);
            }
            var setup = new DnsResponder.Setup(names, OurAddress(), Directory.Exists(store.Root) && store.WriteProblem is null, Forwarders(Saved));
            _setup = new CachedSetup(now, setup);
            return setup;
        }
        catch (Exception e) when (_setup is { } last)
        {
            log.LogDebug(e, "Gamestash DNS: settings not read, answering as before");
            return last.Setup;
        }
    }

    internal async Task<byte[]?> Handle(ReadOnlyMemory<byte> query, IPAddress client, bool tcp, CancellationToken ct)
    {
        var setup = Current();
        if (setup.Healthy && store.WriteProblem is not null) setup = setup with { Healthy = false };
        var (answer, outcome, _) = await responder.HandleAsync(query, client, tcp, setup, ct);
        var c = client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client;
        var seen = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _clients[c.ToString()] = seen;
        if (_clients.Count > 1024)
            foreach (var old in _clients.Where(x => x.Value < seen - 86400).Select(x => x.Key).ToArray()) _clients.TryRemove(old, out var _);
        switch (outcome)
        {
            case DnsResponder.Outcome.Local: Interlocked.Increment(ref _local); break;
            case DnsResponder.Outcome.Forwarded: Interlocked.Increment(ref _forwarded); break;
            case DnsResponder.Outcome.Failed: Interlocked.Increment(ref _failed); break;
            case DnsResponder.Outcome.Refused:
                Interlocked.Increment(ref _refused);
                var now = Environment.TickCount64;
                if (now - Interlocked.Read(ref _loopWarned) > 600_000)
                {
                    Interlocked.Exchange(ref _loopWarned, now);
                    log.LogWarning("Gamestash DNS: {Client} is one of the forwarders and asks Gamestash itself, a loop. Its queries are refused.", c);
                }
                break;
        }
        return answer;
    }

    private async Task UdpLoop(Socket udp, CancellationToken ct)
    {
        using var owned = udp;
        var buffer = new byte[4096];
        EndPoint any = udp.AddressFamily == AddressFamily.InterNetworkV6 ? new IPEndPoint(IPAddress.IPv6Any, 0) : new IPEndPoint(IPAddress.Any, 0);
        long warned = 0;
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try
            {
                r = await udp.ReceiveFromAsync(buffer, SocketFlags.None, any, ct);
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
                continue; // an ICMP "port unreachable" from an earlier answer, or a giant datagram
            }
            catch (SocketException e) when (!ct.IsCancellationRequested)
            {
                // the whole home network may depend on this server: it keeps listening, whatever one packet did
                if (Environment.TickCount64 - warned > 60_000)
                {
                    warned = Environment.TickCount64;
                    log.LogWarning("Gamestash DNS: receiving over UDP failed: {Message}", e.Message);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                continue;
            }
            var query = buffer[..r.ReceivedBytes];
            var from = (IPEndPoint)r.RemoteEndPoint;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (await Handle(query, from.Address, tcp: false, ct) is { } answer)
                        await udp.SendToAsync(answer, SocketFlags.None, from, ct);
                }
                catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                }
                catch (Exception e)
                {
                    log.LogWarning(e, "Gamestash DNS: query from {Client} failed", from.Address);
                }
            }, ct);
        }
    }

    private async Task TcpLoop(Socket tcp, CancellationToken ct)
    {
        using var owned = tcp;
        long warned = 0;
        while (!ct.IsCancellationRequested)
        {
            Socket conn;
            try
            {
                conn = await tcp.AcceptAsync(ct);
            }
            catch (SocketException e) when (!ct.IsCancellationRequested)
            {
                if (Environment.TickCount64 - warned > 60_000)
                {
                    warned = Environment.TickCount64;
                    log.LogWarning("Gamestash DNS: accepting over TCP failed: {Message}", e.Message);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
                continue;
            }
            _ = Task.Run(() => Serve(conn, ct), CancellationToken.None);
        }
    }

    private async Task Serve(Socket conn, CancellationToken ct)
    {
        using var owned = conn;
        var client = ((IPEndPoint)conn.RemoteEndPoint!).Address;
        await using var stream = new NetworkStream(conn, ownsSocket: false);
        var len = new byte[2];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(TimeSpan.FromSeconds(10));
                await stream.ReadExactlyAsync(len, idle.Token);
                var query = new byte[BinaryPrimitives.ReadUInt16BigEndian(len)];
                await stream.ReadExactlyAsync(query, idle.Token);
                if (await Handle(query, client, tcp: true, ct) is not { } answer) return;
                BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)answer.Length);
                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeCts.CancelAfter(TimeSpan.FromSeconds(10));
                await stream.WriteAsync(len, writeCts.Token);
                await stream.WriteAsync(answer, writeCts.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or EndOfStreamException or ObjectDisposedException)
        {
            // the client is done or went quiet
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Gamestash DNS: query from {Client} over TCP failed", client);
        }
    }
}
