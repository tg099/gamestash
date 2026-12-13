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
    private const int MaxHello = 64 * 1024;
    private const int MaxTlsRecord = 16 * 1024;
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);
    internal static TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(5);
    internal TimeSpan? IdleTimeoutOverride { get; set; }
    private TimeSpan EffectiveIdleTimeout => IdleTimeoutOverride ?? IdleTimeout;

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

    internal async Task HandleAsync(Socket client, CancellationToken stoppingToken)
    {
        using var _ = client;
        client.NoDelay = true;
        ConfigureKeepAlive(client);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(MaxHello);
        var length = 0;
        string? host = null;
        try
        {
            using (var hello = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                hello.CancelAfter(HelloTimeout);
                while (host is null && length < MaxHello)
                {
                    var n = await client.ReceiveAsync(buffer.AsMemory(length, MaxHello - length), SocketFlags.None, hello.Token);
                    if (n == 0) return;
                    length += n;
                    var parsed = TryReadServerName(buffer.AsSpan(0, length), out host);
                    if (parsed is HelloParse.Invalid or HelloParse.NoName) return;
                }
            }
            if (host is null) return;

            using var server = await ConnectUpstreamAsync(host, stoppingToken);
            if (server is null) return;

            await using var a = new NetworkStream(client, ownsSocket: false);
            await using var b = new NetworkStream(server, ownsSocket: false);
            using (var writeHello = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                writeHello.CancelAfter(HelloTimeout);
                await b.WriteAsync(buffer.AsMemory(0, length), writeHello.Token);
            }

            // return the 64 KiB hello buffer before entering the long-lived tunnel
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            buffer = null;

            long lastActivity = Environment.TickCount64;
            void Touch() => Volatile.Write(ref lastActivity, Environment.TickCount64);

            using var done = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var up = Pump(a, b, server, Touch, done.Token);
            var down = Pump(b, a, client, Touch, done.Token);
            var both = Task.WhenAll(up, down);
            var watchdog = WatchIdleAsync(both, () => Volatile.Read(ref lastActivity), EffectiveIdleTimeout, done);

            await both;
            await done.CancelAsync();
            try { await watchdog; } catch (OperationCanceledException) { }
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
        finally
        {
            if (buffer is not null) System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<Socket?> ConnectUpstreamAsync(string host, CancellationToken stoppingToken)
    {
        using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        resolveCts.CancelAfter(HelloTimeout);
        var targets = await resolver.ResolveAllAsync(host, 443, resolveCts.Token);
        var perTarget = targets.Count > 1
            ? TimeSpan.FromMilliseconds(Math.Max(2000, HelloTimeout.TotalMilliseconds / targets.Count))
            : HelloTimeout;
        Exception? last = null;
        foreach (var target in targets)
        {
            var server = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            ConfigureKeepAlive(server);
            try
            {
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                connect.CancelAfter(perTarget);
                await server.ConnectAsync(target, connect.Token);
                return server;
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException && !stoppingToken.IsCancellationRequested)
            {
                server.Dispose();
                last = e;
            }
            catch
            {
                server.Dispose();
                throw;
            }
        }
        if (last is not null) throw last;
        return null;
    }

    private static async Task WatchIdleAsync(Task both, Func<long> lastActivity, TimeSpan idleTimeout, CancellationTokenSource done)
    {
        var timeoutMs = (long)Math.Max(1, idleTimeout.TotalMilliseconds);
        var checkInterval = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs / 4, 50, 10_000));
        while (!both.IsCompleted && !done.IsCancellationRequested)
        {
            var elapsed = Environment.TickCount64 - lastActivity();
            if (elapsed >= timeoutMs)
            {
                await done.CancelAsync();
                return;
            }
            var wait = TimeSpan.FromMilliseconds(Math.Min(checkInterval.TotalMilliseconds, timeoutMs - elapsed));
            try
            {
                await Task.Delay(wait, done.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static async Task Pump(Stream from, Stream to, Socket toSocket, Action touch, CancellationToken ct)
    {
        var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 16);
        try
        {
            while (true)
            {
                var n = await from.ReadAsync(buf, ct);
                if (n == 0) break;
                touch();
                await to.WriteAsync(buf.AsMemory(0, n), ct);
                touch();
            }
            // half-close only the send side; the opposite direction may continue streaming
            toSocket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buf);
        }
    }

    internal static void ConfigureKeepAlive(Socket socket)
    {
        try { socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch (Exception e) when (e is SocketException or PlatformNotSupportedException) { }
        try { socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30); } catch (Exception e) when (e is SocketException or PlatformNotSupportedException) { }
        try { socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10); } catch (Exception e) when (e is SocketException or PlatformNotSupportedException) { }
        try { socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3); } catch (Exception e) when (e is SocketException or PlatformNotSupportedException) { }
    }

    internal enum HelloParse { NeedMore, Found, NoName, Invalid }

    /// <summary>Reads the server name from a TLS ClientHello (RFC 8446 §4.1.2, extension 0 = server_name).</summary>
    internal static HelloParse TryReadServerName(ReadOnlySpan<byte> data, out string? host)
    {
        host = null;
        if (data.Length < 5) return HelloParse.NeedMore;
        if (data[0] != 0x16) return HelloParse.Invalid; // not a handshake record
        var firstRecLen = BinaryPrimitives.ReadUInt16BigEndian(data[3..]);
        if (firstRecLen > MaxTlsRecord) return HelloParse.Invalid;
        if (data.Length < 5 + firstRecLen) return HelloParse.NeedMore;

        ReadOnlySpan<byte> p;
        var first = data.Slice(5, firstRecLen);
        if (first.Length >= 4)
        {
            if (first[0] != 0x01) return HelloParse.Invalid; // ClientHello
            var helloLength = (first[1] << 16) | (first[2] << 8) | first[3];
            if (helloLength + 4 > MaxHello) return HelloParse.Invalid;
            if (helloLength + 4 <= first.Length)
            {
                p = first.Slice(4, helloLength);
            }
            else
            {
                var reassembled = ReassembleHandshake(data, helloLength + 4, out var parseState);
                if (parseState != HelloParse.Found) return parseState;
                p = reassembled.AsSpan(4, helloLength);
            }
        }
        else
        {
            // ClientHello handshake header itself is split across tiny TLS records (e.g. 1-byte first record)
            var header = ReassembleHandshake(data, 4, out var hdrState);
            if (hdrState != HelloParse.Found) return hdrState;
            if (header[0] != 0x01) return HelloParse.Invalid;
            var helloLength = (header[1] << 16) | (header[2] << 8) | header[3];
            if (helloLength + 4 > MaxHello) return HelloParse.Invalid;
            var reassembled = ReassembleHandshake(data, helloLength + 4, out var parseState);
            if (parseState != HelloParse.Found) return parseState;
            p = reassembled.AsSpan(4, helloLength);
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
                        if (nameLen == 0) return HelloParse.Invalid;
                        var candidate = Encoding.ASCII.GetString(ext.Slice(j, nameLen));
                        if (Uri.CheckHostName(candidate) == UriHostNameType.Unknown) return HelloParse.Invalid;
                        host = candidate;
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

    private static byte[] ReassembleHandshake(ReadOnlySpan<byte> data, int needed, out HelloParse state)
    {
        var assembled = new byte[needed];
        var copied = 0;
        var pos = 0;
        while (copied < needed)
        {
            if (pos + 5 > data.Length) { state = HelloParse.NeedMore; return []; }
            if (data[pos] != 0x16) { state = HelloParse.Invalid; return []; }
            var recLen = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 3)..]);
            if (recLen > MaxTlsRecord) { state = HelloParse.Invalid; return []; }
            if (pos + 5 + recLen > data.Length) { state = HelloParse.NeedMore; return []; }
            var take = Math.Min(recLen, needed - copied);
            data.Slice(pos + 5, take).CopyTo(assembled.AsSpan(copied));
            copied += take;
            pos += 5 + recLen;
        }
        state = HelloParse.Found;
        return assembled;
    }
}
