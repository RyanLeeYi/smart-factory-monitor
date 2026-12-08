using System.Text.Json;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;
using SmartFactory.Shared;

namespace SmartFactory.Simulator;

/// <summary>Ticks the engine on a timer and publishes every message with QoS 1.</summary>
public sealed class SimulatorWorker(
    SimulatorEngine engine,
    IOptions<SimulatorOptions> options,
    MqttSettings mqtt,
    PublishStats stats,
    ILogger<SimulatorWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var clientOptions = MqttConnection.Options(mqtt, $"simulator-{Environment.MachineName}").WithCleanStart(true).Build();
        using var connection = new MqttConnection(clientOptions, logger);
        var connectLoop = connection.RunAsync(ct);

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.Value.TickMilliseconds));
        logger.LogInformation("Simulating {Count} machines", engine.MachineIds.Count);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var tick = engine.Tick(DateTimeOffset.UtcNow);
                if (!connection.Client.IsConnected)
                {
                    stats.AddDropped(tick.Telemetry.Count + tick.Lots.Count);
                    continue;
                }
                await PublishAsync(connection.Client, tick, ct);
            }
        }
        catch (OperationCanceledException) { }
        await connectLoop;
    }

    private async Task PublishAsync(IMqttClient client, SimulatorTick tick, CancellationToken ct)
    {
        var messages = tick.Telemetry.Select(t => Message(Topics.Telemetry(t.MachineId), t))
            .Concat(tick.Lots.Select(l => Message(Topics.Lot(l.MachineId), l)));
        try
        {
            // Publish concurrently: QoS 1 waits for PUBACK, sequential sends cap throughput.
            await Task.WhenAll(messages.Select(m => client.PublishAsync(m, ct)));
            stats.AddPublished(tick.Telemetry.Count + tick.Lots.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stats.AddDropped(tick.Telemetry.Count + tick.Lots.Count);
            logger.LogWarning("Publish failed: {Message}", ex.Message);
        }
    }

    private static MqttApplicationMessage Message<T>(string topic, T payload) =>
        new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(JsonSerializer.SerializeToUtf8Bytes(payload, Json.Options))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();
}

public sealed class PublishStats
{
    private long _published;
    private long _dropped;
    public long Published => Interlocked.Read(ref _published);
    public long Dropped => Interlocked.Read(ref _dropped);
    public void AddPublished(int n) => Interlocked.Add(ref _published, n);
    public void AddDropped(int n) => Interlocked.Add(ref _dropped, n);
}
