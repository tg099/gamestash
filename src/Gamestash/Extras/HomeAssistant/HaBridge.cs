using System.Net.Sockets;
using Gamestash.Data;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Texts;
using Gamestash.Updates;
using MQTTnet;
using MQTTnet.Adapter;
using MQTTnet.Exceptions;

namespace Gamestash.Extras.HomeAssistant;

public interface IHaReadings
{
    HaReadings Read(bool commandedGameMode);
}

/// <summary>Readings from the cache, the traffic counters and the update check.</summary>
public sealed class LiveReadings(CacheStore store, Traffic traffic, UpdateChecker updates, IServiceProvider services) : IHaReadings
{
    public HaReadings Read(bool commandedGameMode)
    {
        var today = traffic.Totals(traffic.Day(0));
        var all = traffic.Totals();
        var line = traffic.LineBytesPerSecond;
        var now = traffic.Current;
        return new HaReadings(
            store.UsedBytes,
            store.LimitBytes,
            today.Hit,
            today.Miss,
            line > 0 ? all.Hit / line : 0,
            now.Sessions.Sum(s => s.HitSpeed),
            now.InternetSpeed,
            line,
            now.Sessions.Count(s => s.Active),
            updates.Current().Available,
            services.GetService<IGameModeState>()?.Active ?? commandedGameMode);
    }
}

/// <summary>
/// Keeps Gamestash in Home Assistant over MQTT: announces the device (discovery), marks it online with a
/// last will that turns it unavailable when Gamestash goes away, sends changed values every 10 seconds,
/// passes the game mode switch on to <see cref="IGameModeSignals"/>, and reconnects with growing pauses.
/// </summary>
public sealed class HaBridge : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    private readonly Settings _settings;
    private readonly IHaReadings _readings;
    private readonly IGameModeSignals _signals;
    private readonly Func<IMqttConnection> _connect;
    private readonly GamestashConfig _config;
    private readonly TimeProvider _time;
    private readonly ILogger<HaBridge> _log;
    private readonly ServerLanguage? _language;
    private readonly SemaphoreSlim _kick = new(0, 1);
    private readonly Dictionary<string, string> _sent = [];
    private readonly Lock _lock = new();
    private readonly Action? _onLangChanged;
    private CancellationTokenSource _session = new();
    private bool _disposed;
    private volatile HaSettings _current;
    private int _announce = 1;
    private volatile bool _commanded;
    private volatile State _state = new("off", null, null, null, null, 0);

    public sealed record State(string Status, string? Error, string? Detail, long? Since, long? LastPublish, long Messages);

    public HaBridge(Settings settings, IHaReadings readings, IGameModeSignals signals, Func<IMqttConnection> connect,
        GamestashConfig config, TimeProvider time, ILogger<HaBridge> log, ServerLanguage? language = null)
    {
        _language = language;
        // entity names follow the instance's language: announce them again when it changes
        if (language is not null)
        {
            _onLangChanged = () =>
            {
                Interlocked.Exchange(ref _announce, 1);
                ReleaseKick();
            };
            language.Changed += _onLangChanged;
        }
        _settings = settings;
        _readings = readings;
        _signals = signals;
        _connect = connect;
        _config = config;
        _time = time;
        _log = log;
        _current = settings.Get<HaSettings>(HaSettings.Key) ?? new HaSettings();
    }

    public HaSettings Current => _current;

    public State Status => _state;

    /// <summary>Entity names in the instance's language (German without one, as in tests).</summary>
    public ServerTexts Texts => _language?.Texts ?? ServerTexts.German;

    internal static string ClientId => "gamestash-" + new string(Environment.MachineName.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).Take(16).ToArray());

    public void Save(HaSettings s)
    {
        _settings.Set(HaSettings.Key, s);
        lock (_lock)
        {
            _current = s;
            if (!_disposed) _session.Cancel();
        }
    }

    private void ReleaseKick()
    {
        try
        {
            if (_kick.CurrentCount == 0) _kick.Release();
        }
        catch (Exception e) when (e is SemaphoreFullException or ObjectDisposedException) { }
    }

    private void DrainKick()
    {
        try
        {
            while (_kick.Wait(0)) { }
        }
        catch (ObjectDisposedException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var backoff = TimeSpan.FromSeconds(2);
        while (!stoppingToken.IsCancellationRequested)
        {
            HaSettings s;
            CancellationTokenSource session;
            lock (_lock)
            {
                if (_session.IsCancellationRequested)
                {
                    _session.Dispose();
                    _session = new CancellationTokenSource();
                }
                session = _session;
                s = _current;
            }
            if (!s.Enabled || s.Host.Length == 0)
            {
                _state = new State("off", null, null, null, null, 0);
                await WaitAsync(Timeout.InfiniteTimeSpan, session.Token, stoppingToken);
                continue;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, session.Token);
            var conn = _connect();
            var connectedAt = (long?)null;
            try
            {
                _state = _state with { Status = "connecting" };
                await RunAsync(conn, s, () => connectedAt = Now, linked.Token);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                // settings changed or shutting down: leave cleanly, then start over with the new settings
                await LeaveAsync(conn);
                await conn.DisposeAsync();
                backoff = TimeSpan.FromSeconds(2);
                continue;
            }
            catch (Exception e)
            {
                var (code, detail) = Describe(e);
                _state = new State("error", code, detail, null, _state.LastPublish, _state.Messages);
                _log.LogInformation("Home Assistant (MQTT {Host}:{Port}): {Detail}", s.Host, s.Port, detail);
            }
            await conn.DisposeAsync();
            // a connection that held for a while starts the pauses from the beginning again
            if (connectedAt is { } at && Now - at > 60) backoff = TimeSpan.FromSeconds(2);
            await WaitAsync(backoff, session.Token, stoppingToken);
            backoff = TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, backoff.Ticks * 2));
        }
    }

    private long Now => _time.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>One connection: announce, then report until it drops or is cancelled.</summary>
    internal async Task RunAsync(IMqttConnection conn, HaSettings s, Action connected, CancellationToken ct)
    {
        DrainKick();
        conn.Received = (topic, payload) => OnMessageAsync(s, topic, payload);
        await conn.ConnectAsync(s, ClientId, (HaDiscovery.Availability, "offline"), ct);
        connected();
        _state = new State("connected", null, null, Now, _state.LastPublish, _state.Messages);
        _log.LogInformation("Home Assistant: connected to MQTT broker {Host}:{Port}", s.Host, s.Port);
        lock (_sent) _sent.Clear();
        Interlocked.Exchange(ref _announce, 1);
        await conn.SubscribeAsync(HaDiscovery.GameModeCommand, ct);
        // Home Assistant says "online" here after it restarted: then it needs the discovery again
        await conn.SubscribeAsync($"{s.Prefix.Trim('/')}/status", ct);
        while (true)
        {
            if (!conn.IsConnected) throw new MqttConnectionLostException();
            await TickAsync(conn, s, ct);
            await WaitAsync(Every, ct, ct);
        }
    }

    /// <summary>Announces the device if needed, then sends what changed since the last time.</summary>
    internal async Task TickAsync(IMqttConnection conn, HaSettings s, CancellationToken ct)
    {
        var count = 0;
        if (Interlocked.Exchange(ref _announce, 0) != 0)
        {
            lock (_sent) _sent.Clear();
            var texts = Texts;
            foreach (var e in HaDiscovery.Entities)
            {
                await conn.PublishAsync(HaDiscovery.ConfigTopic(s.Prefix, e), HaDiscovery.Config(e, _config.Version, _config.Source, texts), retain: true, ct);
                count++;
            }
            await conn.PublishAsync(HaDiscovery.Availability, "online", retain: true, ct);
            count++;
        }
        foreach (var (id, value) in HaDiscovery.States(_readings.Read(_commanded)))
        {
            lock (_sent)
                if (_sent.TryGetValue(id, out var old) && old == value) continue;
            await conn.PublishAsync(HaDiscovery.StateTopic(id), value, retain: true, ct);
            lock (_sent) _sent[id] = value;
            count++;
        }
        if (count > 0) _state = _state with { LastPublish = Now, Messages = _state.Messages + count };
    }

    internal Task OnMessageAsync(HaSettings s, string topic, string payload)
    {
        var text = payload.Trim();
        if (topic == HaDiscovery.GameModeCommand)
        {
            if (text.Equals("ON", StringComparison.OrdinalIgnoreCase) || text.Equals("OFF", StringComparison.OrdinalIgnoreCase))
            {
                var on = text.Equals("ON", StringComparison.OrdinalIgnoreCase);
                _commanded = on;
                _signals.Report("mqtt", on, "Home Assistant");
                ReleaseKick();
            }
        }
        else if (topic == $"{s.Prefix.Trim('/')}/status" && text.Equals("online", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Exchange(ref _announce, 1);
            ReleaseKick();
        }
        return Task.CompletedTask;
    }

    private async Task WaitAsync(TimeSpan delay, CancellationToken session, CancellationToken stopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session, stopping);
        try
        {
            await _kick.WaitAsync(delay, linked.Token);
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested && session != stopping)
        {
            // new settings: go on at once
        }
    }

    private static async Task LeaveAsync(IMqttConnection conn)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            if (conn.IsConnected) await conn.PublishAsync(HaDiscovery.Availability, "offline", retain: true, cts.Token);
            await conn.DisconnectAsync(cts.Token);
        }
        catch (Exception)
        {
            // the last will says the same
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _state = _state with { Status = "off" };
    }

    public override void Dispose()
    {
        if (_language is not null && _onLangChanged is not null) _language.Changed -= _onLangChanged;
        base.Dispose();
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _session.Dispose();
        }
        _kick.Dispose();
    }

    /// <summary>A code the UI explains in plain words, and the technical detail for the curious.</summary>
    internal static (string Code, string Detail) Describe(Exception e) => e switch
    {
        MqttRefusedException r => (r.Reason is "BadUserNameOrPassword" or "NotAuthorized" ? "auth" : "refused", r.Message),
        // MQTTnet only names the broker's reason in the message ("… BadUserNameOrPassword …")
        MqttConnectingFailedException f when f.Message.Contains("UserNameOrPassword", StringComparison.OrdinalIgnoreCase)
            || f.Message.Contains("NotAuthorized", StringComparison.OrdinalIgnoreCase) => ("auth", f.Message),
        MqttConnectingFailedException f when Find<SocketException>(f) is null && Find<System.Security.Authentication.AuthenticationException>(f) is null
            => ("refused", f.Message),
        MqttConnectionLostException => ("lost", e.Message),
        _ when Find<System.Security.Authentication.AuthenticationException>(e) is { } tls => ("tls", tls.Message),
        _ when Find<SocketException>(e) is { } sock => (sock.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData ? "host" : "unreachable", sock.Message),
        MqttCommunicationTimedOutException or TimeoutException => ("timeout", e.Message),
        _ => ("other", e.Message),
    };

    private static T? Find<T>(Exception? e) where T : Exception
    {
        for (; e is not null; e = e.InnerException)
            if (e is T t) return t;
        return null;
    }

    private sealed class MqttConnectionLostException() : Exception("Connection to the broker lost");
}
