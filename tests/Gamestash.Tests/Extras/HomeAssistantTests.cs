using System.Collections.Concurrent;
using System.Text.Json;
using Gamestash.Extras.HomeAssistant;
using Gamestash.Prefill;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests.Extras;

/// <summary>Stands in for a broker: remembers what was published and lets the test send messages in.</summary>
internal sealed class FakeMqtt : IMqttConnection
{
    public ConcurrentQueue<(string Topic, string Payload, bool Retain)> Published { get; } = new();
    public ConcurrentQueue<string> Subscribed { get; } = new();
    public (string Topic, string Payload)? Will { get; private set; }
    public string? ClientId { get; private set; }
    public bool IsConnected { get; set; }
    public Func<string, string, Task>? Received { get; set; }
    public Exception? FailConnect { get; set; }

    public Task ConnectAsync(HaSettings s, string clientId, (string Topic, string Payload) will, CancellationToken ct)
    {
        if (FailConnect is not null) throw FailConnect;
        Will = will;
        ClientId = clientId;
        IsConnected = true;
        return Task.CompletedTask;
    }

    public Task PublishAsync(string topic, string payload, bool retain, CancellationToken ct)
    {
        Published.Enqueue((topic, payload, retain));
        return Task.CompletedTask;
    }

    public Task SubscribeAsync(string topic, CancellationToken ct)
    {
        Subscribed.Enqueue(topic);
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken ct)
    {
        IsConnected = false;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Dictionary<string, string> Last() => Published.GroupBy(p => p.Topic).ToDictionary(g => g.Key, g => g.Last().Payload);
}

internal sealed class FakeReadings : IHaReadings
{
    public HaReadings Value { get; set; } = new(812_400_000_000, 1_900_000_000_000, 34_560_000_000, 1_200_000_000, 5 * 3600, 245_000_000, 4_800_000, 4_900_000, 2, false, false);
    public bool LastCommanded { get; private set; }
    public int Reads;

    public HaReadings Read(bool commandedGameMode)
    {
        Interlocked.Increment(ref Reads);
        LastCommanded = commandedGameMode;
        return Value with { GameMode = commandedGameMode };
    }
}

internal sealed class RecordingSignals : IGameModeSignals
{
    public ConcurrentQueue<(string Source, bool Active, string? Reason)> Reports { get; } = new();
    public void Report(string source, bool active, string? reason, string? gameId = null) => Reports.Enqueue((source, active, reason));
}

public sealed class HomeAssistantTests : IDisposable
{
    private readonly TempData _data = new();
    private readonly FakeReadings _readings = new();
    private readonly RecordingSignals _signals = new();
    private readonly HaSettings _s = new(true, "mqtt.local", 1883, false, "ha", "pw", "homeassistant");

    public void Dispose() => _data.Dispose();

    private HaBridge Make(Func<IMqttConnection> connect) =>
        new(_data.Settings, _readings, _signals, connect, _data.Config, TimeProvider.System, NullLogger<HaBridge>.Instance);

    [Fact]
    public void Discovery_describes_one_device_with_all_entities()
    {
        var topics = HaDiscovery.Entities.Select(e => HaDiscovery.ConfigTopic("homeassistant", e)).ToArray();
        Assert.Contains("homeassistant/sensor/gamestash/cache_used/config", topics);
        Assert.Contains("homeassistant/binary_sensor/gamestash/update_available/config", topics);
        Assert.Contains("homeassistant/switch/gamestash/game_mode/config", topics);
        Assert.Equal(11, topics.Distinct().Count());

        foreach (var e in HaDiscovery.Entities)
        {
            var c = JsonDocument.Parse(HaDiscovery.Config(e, "1.4.0", "https://github.com/tg099/gamestash")).RootElement;
            Assert.Equal($"gamestash_{e.Id}", c.GetProperty("unique_id").GetString());
            Assert.Equal($"gamestash/{e.Id}", c.GetProperty("state_topic").GetString());
            Assert.Equal("gamestash/availability", c.GetProperty("availability_topic").GetString());
            var dev = c.GetProperty("device");
            Assert.Equal("gamestash", dev.GetProperty("identifiers")[0].GetString());
            Assert.Equal("Gamestash", dev.GetProperty("name").GetString());
            Assert.Equal("1.4.0", dev.GetProperty("sw_version").GetString());
        }

        var used = JsonDocument.Parse(HaDiscovery.Config(HaDiscovery.Entities.Single(e => e.Id == "cache_used"), "1", "x")).RootElement;
        Assert.Equal("GB", used.GetProperty("unit_of_measurement").GetString());
        Assert.Equal("data_size", used.GetProperty("device_class").GetString());
        Assert.Equal("measurement", used.GetProperty("state_class").GetString());
        var savedTime = JsonDocument.Parse(HaDiscovery.Config(HaDiscovery.Entities.Single(e => e.Id == "saved_time"), "1", "x")).RootElement;
        Assert.Equal("duration", savedTime.GetProperty("device_class").GetString());
        Assert.Equal("measurement", savedTime.GetProperty("state_class").GetString());
        var line = JsonDocument.Parse(HaDiscovery.Config(HaDiscovery.Entities.Single(e => e.Id == "line_speed"), "1", "x")).RootElement;
        Assert.Equal("Mbit/s", line.GetProperty("unit_of_measurement").GetString());
        var sw = JsonDocument.Parse(HaDiscovery.Config(HaDiscovery.Entities.Single(e => e.Id == "game_mode"), "1", "x")).RootElement;
        Assert.Equal("gamestash/game_mode/set", sw.GetProperty("command_topic").GetString());
        Assert.False(sw.TryGetProperty("unit_of_measurement", out _));
    }

    [Fact]
    public void States_are_rounded_in_invariant_units()
    {
        var s = HaDiscovery.States(_readings.Value);
        Assert.Equal("812.4", s["cache_used"]);
        Assert.Equal("42.8", s["cache_used_percent"]);
        Assert.Equal("34.56", s["today_from_cache"]);
        Assert.Equal("1.2", s["today_from_internet"]);
        Assert.Equal("5", s["saved_time"]);
        Assert.Equal("245", s["speed_from_cache"]);
        Assert.Equal("4.8", s["speed_from_internet"]);
        Assert.Equal("39", s["line_speed"]);
        Assert.Equal("2", s["active_downloads"]);
        Assert.Equal("OFF", s["update_available"]);
        Assert.Equal("OFF", s["game_mode"]);
    }

    [Fact]
    public async Task First_tick_announces_then_only_changes_are_sent()
    {
        using var bridge = Make(() => new FakeMqtt());
        var mqtt = new FakeMqtt { IsConnected = true };
        await bridge.TickAsync(mqtt, _s, default);
        Assert.Equal(HaDiscovery.Entities.Length + 1 + 11, mqtt.Published.Count);
        Assert.All(mqtt.Published, p => Assert.True(p.Retain));
        Assert.Equal("online", mqtt.Last()["gamestash/availability"]);

        while (mqtt.Published.TryDequeue(out _)) { }
        await bridge.TickAsync(mqtt, _s, default);
        Assert.Empty(mqtt.Published);

        _readings.Value = _readings.Value with { ActiveDownloads = 3, CacheSpeed = 245_040_000 };
        await bridge.TickAsync(mqtt, _s, default);
        // 245.04 MB/s still shows as 245: only the download count changed
        Assert.Equal([("gamestash/active_downloads", "3", true)], mqtt.Published.ToArray());
    }

    [Fact]
    public async Task Game_mode_switch_goes_to_the_signals_and_HA_restart_re_announces()
    {
        using var bridge = Make(() => new FakeMqtt());
        var mqtt = new FakeMqtt { IsConnected = true };
        await bridge.TickAsync(mqtt, _s, default);

        await bridge.OnMessageAsync(_s, "gamestash/game_mode/set", "ON");
        Assert.Equal(("mqtt", true, "Home Assistant"), Assert.Single(_signals.Reports));
        while (mqtt.Published.TryDequeue(out _)) { }
        await bridge.TickAsync(mqtt, _s, default);
        Assert.Equal([("gamestash/game_mode", "ON", true)], mqtt.Published.ToArray());

        await bridge.OnMessageAsync(_s, "homeassistant/status", "online");
        while (mqtt.Published.TryDequeue(out _)) { }
        await bridge.TickAsync(mqtt, _s, default);
        Assert.Contains(mqtt.Published, p => p.Topic == "homeassistant/sensor/gamestash/cache_used/config");
        Assert.Contains(mqtt.Published, p => p.Topic == "gamestash/cache_used");
    }

    [Fact]
    public async Task Running_bridge_connects_with_last_will_and_subscribes()
    {
        var mqtt = new FakeMqtt();
        using var bridge = Make(() => mqtt);
        bridge.Save(_s);
        await bridge.StartAsync(default);
        await Wait.Until(() => mqtt.Last().ContainsKey("gamestash/cache_used"));
        Assert.Equal(("gamestash/availability", "offline"), mqtt.Will);
        Assert.Contains("gamestash/game_mode/set", mqtt.Subscribed);
        Assert.Contains("homeassistant/status", mqtt.Subscribed);
        Assert.Equal("connected", bridge.Status.Status);

        // switched off: says goodbye
        bridge.Save(_s with { Enabled = false });
        await Wait.Until(() => bridge.Status.Status == "off");
        Assert.Equal("offline", mqtt.Last()["gamestash/availability"]);
        await bridge.StopAsync(default);
    }

    [Fact]
    public async Task Failed_connection_is_reported_and_retried()
    {
        var attempts = 0;
        using var bridge = Make(() =>
        {
            Interlocked.Increment(ref attempts);
            return new FakeMqtt { FailConnect = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused) };
        });
        bridge.Save(_s);
        await bridge.StartAsync(default);
        await Wait.Until(() => bridge.Status.Status == "error");
        Assert.Equal("unreachable", bridge.Status.Error);
        await Wait.Until(() => attempts >= 2, 8000);
        await bridge.StopAsync(default);
    }

    [Fact]
    public void Connection_errors_get_codes_the_UI_explains()
    {
        Assert.Equal("auth", HaBridge.Describe(new MqttRefusedException("BadUserNameOrPassword", null)).Code);
        Assert.Equal("auth", HaBridge.Describe(new MqttRefusedException("NotAuthorized", null)).Code);
        Assert.Equal("refused", HaBridge.Describe(new MqttRefusedException("ServerUnavailable", null)).Code);
        Assert.Equal("host", HaBridge.Describe(new Exception("x", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound))).Code);
        Assert.Equal("tls", HaBridge.Describe(new Exception("x", new System.Security.Authentication.AuthenticationException("bad cert"))).Code);
    }

    [Fact]
    public async Task Repeated_saves_do_not_leak_kick_permits_into_spin_loop()
    {
        var mqtt = new FakeMqtt();
        using var bridge = Make(() => mqtt);
        for (var i = 0; i < 5; i++)
            bridge.Save(_s with { Prefix = $"ha{i}" });

        await bridge.StartAsync(default);
        await Wait.Until(() => mqtt.Published.Any(p => p.Topic == "ha4/sensor/gamestash/cache_used/config")
            && mqtt.Last().ContainsKey("gamestash/cache_used"));

        var readsAfterConnect = Volatile.Read(ref _readings.Reads);
        await Task.Delay(250);
        // Must stay idle waiting for the 10-second Every interval (no spin-loop ticks from leaked _kick permits)
        Assert.Equal(1, readsAfterConnect);
        Assert.Equal(readsAfterConnect, Volatile.Read(ref _readings.Reads));
        await bridge.StopAsync(default);
    }
}
