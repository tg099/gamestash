using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;

namespace Gamestash.Ubisoft;

/// <summary>
/// Ubisoft Connect's "Demux": one TLS connection to dmx.upc.ubisoft.com that carries requests to Demux
/// itself and, inside it, connections to named services (ownership_service, download_service). Every
/// message is protobuf behind a 4-byte big-endian length; service messages travel as data pushes on their
/// connection and carry their own length prefix. Answers are matched by request id.
/// </summary>
internal sealed class Demux : IAsyncDisposable
{
    public const string Host = "dmx.upc.ubisoft.com";
    private const int Port = 443;
    /// <summary>The Ubisoft Connect build Gamestash introduces itself as.</summary>
    public const uint ClientVersion = 13393;
    internal const int MaxMessage = 64 << 20;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly Lock _pendingLock = new();
    private readonly Dictionary<uint, TaskCompletionSource<ProtoMessage>> _pending = new();
    private readonly ConcurrentDictionary<uint, DemuxConnection> _connections = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _reader = Task.CompletedTask;
    private int _nextId;
    private int _disposed;
    private bool _closed;

    private Demux(TcpClient tcp, SslStream ssl, ILogger log)
    {
        _tcp = tcp;
        _ssl = ssl;
        _log = log;
    }

    public bool Alive => !_stop.IsCancellationRequested && !Volatile.Read(ref _closed) && _tcp.Connected;

    /// <summary>Connects and signs in with a Ubisoft ticket.</summary>
    public static async Task<Demux> ConnectAsync(string ticket, ILogger log, CancellationToken ct)
    {
        var tcp = new TcpClient();
        SslStream? ssl = null;
        Demux? d = null;
        try
        {
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                await tcp.ConnectAsync(Host, Port, connectCts.Token);
                ssl = new SslStream(tcp.GetStream());
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = Host }, connectCts.Token);
            }
            d = new Demux(tcp, ssl, log);
            d._reader = Task.Run(d.ReadLoopAsync);
            await d.SendAsync(new ProtoWriter().Message(2, new ProtoWriter().Message(4, new ProtoWriter().UInt(1, ClientVersion))), ct);
            var rsp = await d.RequestAsync(r => r.Message(2, new ProtoWriter()
                .Message(1, new ProtoWriter().String(3, ticket))
                .String(2, "uplay_pc")
                .Bool(4, false)), ct);
            var auth = rsp.Message(2) ?? throw new InvalidDataException("Demux sent no sign-in answer");
            if (!auth.Bool(1))
                throw new UbiApiException(auth.Bool(3) ? "Ubisoft account is banned" : "Demux refused the ticket", System.Net.HttpStatusCode.Unauthorized, null);
            return d;
        }
        catch
        {
            if (d is not null) await d.DisposeAsync();
            else
            {
                if (ssl is not null) await ssl.DisposeAsync();
                tcp.Dispose();
            }
            throw;
        }
    }

    /// <summary>Opens a connection to a service by name.</summary>
    public async Task<DemuxConnection> OpenAsync(string service, CancellationToken ct)
    {
        var rsp = await RequestAsync(r => r.Message(3, new ProtoWriter().String(2, service)), ct);
        var open = rsp.Message(3) ?? throw new InvalidDataException($"Demux sent no answer for {service}");
        if (!open.Bool(2)) throw new InvalidDataException($"Demux didn't open {service}");
        var c = new DemuxConnection(this, (uint)open.UInt(1), service);
        _connections[c.Id] = c;
        return c;
    }

    private async Task<ProtoMessage> RequestAsync(Func<ProtoWriter, ProtoWriter> fill, CancellationToken ct)
    {
        var id = (uint)Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<ProtoMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock)
        {
            if (_closed || _stop.IsCancellationRequested) throw new IOException("Demux connection is closed");
            _pending[id] = tcs;
        }
        try
        {
            await SendAsync(new ProtoWriter().Message(1, fill(new ProtoWriter().UInt(1, id))), ct);
            return await tcs.Task.WaitAsync(Timeout, ct);
        }
        finally
        {
            lock (_pendingLock) _pending.Remove(id);
        }
    }

    private void ClosePending()
    {
        List<TaskCompletionSource<ProtoMessage>> pending;
        lock (_pendingLock)
        {
            if (_closed) return;
            _closed = true;
            pending = [.. _pending.Values];
            _pending.Clear();
        }
        foreach (var p in pending) p.TrySetException(new IOException("Demux connection closed"));
    }

    internal Task SendDataAsync(uint connection, byte[] framed, CancellationToken ct) =>
        SendAsync(new ProtoWriter().Message(2, new ProtoWriter().Message(1, new ProtoWriter().UInt(1, connection).Bytes(2, framed))), ct);

    private async Task SendAsync(ProtoWriter upstream, CancellationToken ct)
    {
        var frame = upstream.Framed();
        await _write.WaitAsync(ct);
        try
        {
            await _ssl.WriteAsync(frame, ct);
            await _ssl.FlushAsync(ct);
        }
        finally
        {
            _write.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        var len = new byte[4];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await _ssl.ReadExactlyAsync(len, _stop.Token);
                var n = BinaryPrimitives.ReadUInt32BigEndian(len);
                if (n > MaxMessage) throw new InvalidDataException($"Demux message of {n} bytes");
                var buf = new byte[n];
                await _ssl.ReadExactlyAsync(buf, _stop.Token);
                await HandleAsync(new ProtoMessage(buf));
            }
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or InvalidDataException or ObjectDisposedException or OperationCanceledException)
        {
            if (!_stop.IsCancellationRequested) _log.LogDebug("Demux connection ended: {Message}", e.Message);
        }
        finally
        {
            _stop.Cancel();
            ClosePending();
            foreach (var c in _connections.Values) c.Close();
        }
    }

    private async Task HandleAsync(ProtoMessage downstream)
    {
        if (downstream.Message(1) is { } rsp)
        {
            TaskCompletionSource<ProtoMessage>? tcs;
            lock (_pendingLock) _pending.TryGetValue((uint)rsp.UInt(1), out tcs);
            tcs?.TrySetResult(rsp);
            return;
        }
        if (downstream.Message(2) is not { } push) return;
        if (push.Message(1) is { } data)
        {
            if (_connections.TryGetValue((uint)data.UInt(1), out var c)) c.Feed(data.Field(2)?.Data ?? default);
        }
        else if (push.Message(2) is { } closed)
        {
            if (_connections.TryRemove((uint)closed.UInt(1), out var c)) c.Close();
        }
        else if (push.Field(3) is not null)
        {
            // keep-alive: answered in kind
            await SendAsync(new ProtoWriter().Message(2, new ProtoWriter().Bytes(3, [])), _stop.Token);
        }
        else if (push.Field(5) is not null)
        {
            _log.LogInformation("Ubisoft says client version {Version} is outdated", ClientVersion);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        ClosePending();
        foreach (var c in _connections.Values) c.Close();
        try
        {
            await _ssl.DisposeAsync();
        }
        catch (IOException)
        {
        }
        _tcp.Dispose();
        try
        {
            await _reader;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
        _stop.Dispose();
        _write.Dispose();
    }
}

/// <summary>
/// A connection to one service inside Demux. Its messages are Upstream{request=1: Req{request_id=1 …}}
/// out and Downstream{response=1: Rsp{request_id=1 …}, push=2} back, each behind a 4-byte length; a
/// message may arrive in several data pushes.
/// </summary>
internal sealed class DemuxConnection
{
    private readonly Demux? _demux;
    private readonly Func<uint, byte[], CancellationToken, Task>? _send;
    private readonly Dictionary<uint, TaskCompletionSource<ProtoMessage>> _pending = new();
    private readonly Lock _pendingLock = new();
    private readonly Lock _lock = new();
    private readonly MemoryStream _buffer = new();
    private int _nextId;
    private bool _closed;

    internal DemuxConnection(Demux demux, uint id, string service)
    {
        _demux = demux;
        Id = id;
        Service = service;
    }

    internal DemuxConnection(Func<uint, byte[], CancellationToken, Task> send, uint id, string service)
    {
        _send = send;
        Id = id;
        Service = service;
    }

    public uint Id { get; }
    public string Service { get; }

    /// <summary>Sends a request; <paramref name="fill"/> adds its fields after request_id. Returns the Rsp.</summary>
    public async Task<ProtoMessage> RequestAsync(Func<ProtoWriter, ProtoWriter> fill, CancellationToken ct, TimeSpan? timeout = null)
    {
        var id = (uint)Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<ProtoMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock)
        {
            if (_closed) throw new IOException($"{Service} connection is closed");
            _pending[id] = tcs;
        }
        try
        {
            var framed = new ProtoWriter().Message(1, fill(new ProtoWriter().UInt(1, id))).Framed();
            if (_demux is not null) await _demux.SendDataAsync(Id, framed, ct);
            else await _send!(Id, framed, ct);
            return await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(60), ct);
        }
        finally
        {
            lock (_pendingLock) _pending.Remove(id);
        }
    }

    internal void Feed(ReadOnlyMemory<byte> data)
    {
        var done = new List<ProtoMessage>();
        var broken = false;
        lock (_lock)
        {
            _buffer.Write(data.Span);
            while (true)
            {
                var buf = _buffer.GetBuffer().AsSpan(0, (int)_buffer.Length);
                if (buf.Length < 4) break;
                var length = BinaryPrimitives.ReadUInt32BigEndian(buf);
                if (length > Demux.MaxMessage)
                {
                    // not a length this service sends: the stream is out of step, nothing after it can be read
                    _buffer.SetLength(0);
                    broken = true;
                    break;
                }
                var n = (int)length;
                if (buf.Length - 4 < n) break;
                done.Add(new ProtoMessage(buf.Slice(4, n).ToArray()));
                var rest = buf[(4 + n)..].ToArray();
                _buffer.SetLength(0);
                _buffer.Write(rest);
            }
        }
        foreach (var m in done)
            if (m.Message(1) is { } rsp)
            {
                TaskCompletionSource<ProtoMessage>? tcs;
                lock (_pendingLock) _pending.TryGetValue((uint)rsp.UInt(1), out tcs);
                tcs?.TrySetResult(rsp);
            }
        if (broken) Close();
    }

    internal void Close()
    {
        List<TaskCompletionSource<ProtoMessage>> pending;
        lock (_pendingLock)
        {
            if (_closed) return;
            _closed = true;
            pending = [.. _pending.Values];
            _pending.Clear();
        }
        foreach (var p in pending) p.TrySetException(new IOException($"{Service} connection closed"));
    }
}
