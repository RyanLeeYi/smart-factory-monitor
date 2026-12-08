using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;

namespace SmartFactory.Shared;

public sealed record MqttSettings(string Host = "localhost", int Port = 1883);

/// <summary>
/// MQTTnet 5 has no managed client, so this keeps one connection alive and
/// calls <paramref name="onConnected"/> after every (re)connect.
/// </summary>
public sealed class MqttConnection(
    MqttClientOptions options,
    ILogger logger,
    Func<IMqttClient, MqttClientConnectResult, CancellationToken, Task>? onConnected = null) : IDisposable
{
    public IMqttClient Client { get; } = new MqttClientFactory().CreateMqttClient();

    public static MqttClientOptionsBuilder Options(MqttSettings s, string clientId) =>
        new MqttClientOptionsBuilder()
            .WithTcpServer(s.Host, s.Port)
            .WithClientId(clientId)
            .WithProtocolVersion(MqttProtocolVersion.V500);

    /// <summary>Connects and keeps reconnecting until cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!Client.IsConnected)
            {
                try
                {
                    var result = await Client.ConnectAsync(options, ct);
                    logger.LogInformation("MQTT connected as {ClientId} (session present: {Session})",
                        options.ClientId, result.IsSessionPresent);
                    if (onConnected is not null) await onConnected(Client, result, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("MQTT connect failed: {Message}", ex.Message);
                }
            }
            try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
        }
        if (Client.IsConnected)
        {
            try { await Client.DisconnectAsync(); } catch (Exception ex) { logger.LogDebug(ex, "MQTT disconnect failed"); }
        }
    }

    public void Dispose() => Client.Dispose();

    public static T? Deserialize<T>(MqttApplicationMessage message)
    {
        var reader = new Utf8JsonReader(message.Payload);
        return JsonSerializer.Deserialize<T>(ref reader, Json.Options);
    }
}
