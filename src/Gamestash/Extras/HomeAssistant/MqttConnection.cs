using System.Text;
using MQTTnet;
using MQTTnet.Protocol;

namespace Gamestash.Extras.HomeAssistant;

/// <summary>What the bridge needs from an MQTT client; small so tests can stand in for a broker.</summary>
public interface IMqttConnection : IAsyncDisposable
{
    bool IsConnected { get; }

    /// <summary>A message arrived on a subscribed topic: (topic, payload).</summary>
    Func<string, string, Task>? Received { get; set; }

    /// <param name="will">published by the broker for us when the connection drops (last will)</param>
    Task ConnectAsync(HaSettings s, string clientId, (string Topic, string Payload) will, CancellationToken ct);

    Task PublishAsync(string topic, string payload, bool retain, CancellationToken ct);

    Task SubscribeAsync(string topic, CancellationToken ct);

    Task DisconnectAsync(CancellationToken ct);
}

/// <summary>MQTTnet behind <see cref="IMqttConnection"/>.</summary>
public sealed class MqttNetConnection : IMqttConnection
{
    private readonly IMqttClient _client = new MqttClientFactory().CreateMqttClient();

    public MqttNetConnection()
    {
        _client.ApplicationMessageReceivedAsync += e =>
            Received?.Invoke(e.ApplicationMessage.Topic, e.ApplicationMessage.ConvertPayloadToString() ?? "") ?? Task.CompletedTask;
    }

    public bool IsConnected => _client.IsConnected;

    public Func<string, string, Task>? Received { get; set; }

    public async Task ConnectAsync(HaSettings s, string clientId, (string Topic, string Payload) will, CancellationToken ct)
    {
        var b = new MqttClientOptionsBuilder()
            .WithTcpServer(s.Host.Trim('[', ']'), s.Port)
            .WithClientId(clientId)
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithTimeout(TimeSpan.FromSeconds(10))
            .WithWillTopic(will.Topic)
            .WithWillPayload(Encoding.UTF8.GetBytes(will.Payload))
            .WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        if (s.User is { Length: > 0 } user) b = b.WithCredentials(user, s.Password ?? "");
        if (s.Tls) b = b.WithTlsOptions(o => o.UseTls());
        var result = await _client.ConnectAsync(b.Build(), ct);
        // MQTTnet 5 reports a refusal in the result instead of throwing
        if (result.ResultCode != MqttClientConnectResultCode.Success) throw new MqttRefusedException(result.ResultCode.ToString(), result.ReasonString);
    }

    public Task PublishAsync(string topic, string payload, bool retain, CancellationToken ct) =>
        _client.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithRetainFlag(retain)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build(), ct);

    public Task SubscribeAsync(string topic, CancellationToken ct) =>
        _client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(topic, MqttQualityOfServiceLevel.AtLeastOnce).Build(), ct);

    public async Task DisconnectAsync(CancellationToken ct)
    {
        if (_client.IsConnected) await _client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), ct);
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>The broker answered, but said no (wrong password, not authorized …).</summary>
public sealed class MqttRefusedException(string reason, string? detail)
    : Exception(string.IsNullOrEmpty(detail) ? $"Broker refused the connection: {reason}" : $"Broker refused the connection: {reason} ({detail})")
{
    public string Reason => reason;
}
