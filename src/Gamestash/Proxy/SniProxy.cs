using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Gamestash.Proxy;

/// <summary>
/// Port 443. Encrypted downloads can't be cached, but the DNS sends their domains here too: the server
/// name is read from the TLS handshake (SNI) and the connection is passed through untouched, like
/// LanCache's sniproxy. Without this, those launchers would break.
/// </summary>
public sealed class SniProxy(GamestashConfig config, IUpstreamResolver resolver, ILogger<SniProxy> log) : BackgroundService
{
    private const int MaxHello = 16 * 1024;
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (config.HttpsPort <= 0) return;
        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.IPv6Any, config.HttpsPort);
            try
            {
                listener.Server.DualMode = true;
                listener.Start(512);
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressFamilyNotSupported or SocketError.AddressNotAvailable or SocketError.ProtocolNotSupported)
            {
                listener.Stop();
                listener = new TcpListener(IPAddress.Any, config.HttpsPort);
                listener.Start(512);
            }
        }
        catch (SocketException e)
        {
            log.LogError("HTTPS passthrough can't listen on port {Port}: {Message}", config.HttpsPort, e.Message);
            return;
        }
        log.LogInformation("HTTPS passthrough on port {Port}", config.HttpsPort);
        long warned = 0;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await listener.AcceptSocketAsync(stoppingToken);
                }
                catch (SocketException e)
                {
                    // a connection that went away while it was accepted, or no file handles left for a
                    // moment: the listener stays, the next connection is taken a moment later
                    if (Environment.TickCount64 - warned > 60_000)
                    {
                        warned = Environment.TickCount64;
                        log.LogWarning("HTTPS passthrough: accepting a connection failed: {Message}", e.Message);
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(100), stoppingToken);
                    continue;
                }
                _ = Task.Run(() => HandleAsync(socket, stoppingToken), CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleAsync(Socket client, CancellationToken stoppingToken)
    {
        using var _ = client;
        client.NoDelay = true;
        var buffer = new byte[MaxHello];
        var length = 0;
        string? host = null;
        try
        {
            using (var hello = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                hello.CancelAfter(HelloTimeout);
                while (host is null && length < buffer.Length)
                {
                    var n = await client.ReceiveAsync(buffer.AsMemory(length), SocketFlags.None, hello.Token);
                    if (n == 0) return;
                    length += n;
                    var parsed = TryReadServerName(buffer.AsSpan(0, length), out host);
                    if (parsed == HelloParse.Invalid) return;
                    if (parsed == HelloParse.NoName) return;
                }
            }
            if (host is null) return;

            var target = await resolver.ResolveAsync(host, 443, stoppingToken);
            using var server = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                connect.CancelAfter(HelloTimeout);
                await server.ConnectAsync(target, connect.Token);
            }

            await using var a = new NetworkStream(client, ownsSocket: false);
            await using var b = new NetworkStream(server, ownsSocket: false);
            await b.WriteAsync(buffer.AsMemory(0, length), stoppingToken);
            using var done = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var up = Pump(a, b, server, done.Token);
            var down = Pump(b, a, client, done.Token);
            await Task.WhenAny(up, down);
            // one side finished: give the other a moment to drain, then close both
            await Task.WhenAny(Task.WhenAll(up, down), Task.Delay(TimeSpan.FromSeconds(5), stoppingToken));
            await done.CancelAsync();
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException or UpstreamException or ObjectDisposedException)
        {
            if (host is not null && e is UpstreamException or SocketException)
                log.LogDebug("HTTPS passthrough to {Host} failed: {Message}", host, e.Message);
        }
        catch (Exception e)
        {
            // one connection's problem never reaches the listener
            log.LogWarning(e, "HTTPS passthrough to {Host} failed", host ?? "?");
        }
    }

    private static async Task Pump(Stream from, Stream to, Socket toSocket, CancellationToken ct)
    {
        try
        {
            await from.CopyToAsync(to, 1 << 16, ct);
            toSocket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    internal enum HelloParse { NeedMore, Found, NoName, Invalid }

    /// <summary>Reads the server name from a TLS ClientHello (RFC 8446 §4.1.2, extension 0 = server_name).</summary>
    internal static HelloParse TryReadServerName(ReadOnlySpan<byte> data, out string? host)
    {
        host = null;
        if (data.Length < 5) return HelloParse.NeedMore;
        if (data[0] != 0x16) return HelloParse.Invalid; // not a handshake record
        var recordLength = BinaryPrimitives.ReadUInt16BigEndian(data[3..]);
        if (data.Length < 5 + recordLength) return HelloParse.NeedMore;
        var first = data.Slice(5, recordLength);
        if (first.Length < 4 || first[0] != 0x01) return HelloParse.Invalid; // ClientHello
        var helloLength = (first[1] << 16) | (first[2] << 8) | first[3];
        ReadOnlySpan<byte> p;
        if (helloLength + 4 <= first.Length)
        {
            p = first.Slice(4, helloLength);
        }
        else
        {
            // ClientHello split across consecutive TLS handshake records
            var total = helloLength + 4;
            if (total > MaxHello) return HelloParse.Invalid;
            var assembled = new byte[total];
            var copied = first.Length;
            first.CopyTo(assembled);
            var pos = 5 + recordLength;
            while (copied < total)
            {
                if (pos + 5 > data.Length) return HelloParse.NeedMore;
                if (data[pos] != 0x16) return HelloParse.Invalid;
                var nextLen = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 3)..]);
                if (pos + 5 + nextLen > data.Length) return HelloParse.NeedMore;
                var take = Math.Min(nextLen, total - copied);
                data.Slice(pos + 5, take).CopyTo(assembled.AsSpan(copied));
                copied += take;
                pos += 5 + nextLen;
            }
            p = assembled.AsSpan(4, helloLength);
        }
        var i = 2 + 32; // version + random
        if (p.Length < i + 1) return HelloParse.Invalid;
        i += 1 + p[i]; // session id
        if (p.Length < i + 2) return HelloParse.Invalid;
        i += 2 + BinaryPrimitives.ReadUInt16BigEndian(p[i..]); // cipher suites
        if (p.Length < i + 1) return HelloParse.Invalid;
        i += 1 + p[i]; // compression methods
        if (p.Length < i + 2) return HelloParse.NoName; // no extensions
        var extEnd = i + 2 + BinaryPrimitives.ReadUInt16BigEndian(p[i..]);
        i += 2;
        if (extEnd > p.Length) return HelloParse.Invalid;
        while (i + 4 <= extEnd)
        {
            var type = BinaryPrimitives.ReadUInt16BigEndian(p[i..]);
            var len = BinaryPrimitives.ReadUInt16BigEndian(p[(i + 2)..]);
            i += 4;
            if (i + len > extEnd) return HelloParse.Invalid;
            if (type == 0)
            {
                var ext = p.Slice(i, len);
                if (ext.Length < 2) return HelloParse.Invalid;
                var listEnd = 2 + BinaryPrimitives.ReadUInt16BigEndian(ext);
                if (listEnd > ext.Length) return HelloParse.Invalid;
                // server_name_list: length(2), then entries of type(1) length(2) name
                var j = 2;
                while (j + 3 <= listEnd)
                {
                    var nameType = ext[j];
                    var nameLen = BinaryPrimitives.ReadUInt16BigEndian(ext[(j + 1)..]);
                    j += 3;
                    if (j + nameLen > listEnd) return HelloParse.Invalid;
                    if (nameType == 0)
                    {
                        host = Encoding.ASCII.GetString(ext.Slice(j, nameLen));
                        return HelloParse.Found;
                    }
                    j += nameLen;
                }
                return HelloParse.NoName;
            }
            i += len;
        }
        return HelloParse.NoName;
    }
}
