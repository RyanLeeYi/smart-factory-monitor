using System.Threading.Channels;
using Dapper;
using Microsoft.Data.SqlClient;
using MQTTnet;
using MQTTnet.Protocol;
using SmartFactory.Shared;

namespace SmartFactory.Analyzer;

/// <summary>
/// Subscribes to telemetry directly (not via the DB) so alerts fire within milliseconds.
/// On start it replays the last few minutes from the DB to warm the windows, without alerting.
/// </summary>
public sealed class FdcWorker(
    AnalyzerOptions options,
    MqttSettings mqtt,
    IAlertNotifier notifier,
    ILogger<FdcWorker> logger) : BackgroundService
{
    private readonly Channel<Telemetry> _queue = Channel.CreateBounded<Telemetry>(
        new BoundedChannelOptions(100_000) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly FdcPipeline _pipeline = new();
    private readonly AlertPolicy _policy = new(options.AlertCooldown);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Db.EnsureSchemaAsync(options.ConnectionString, logger, ct);
        await WarmUpAsync(ct);

        var clientOptions = MqttConnection.Options(mqtt, $"analyzer-{Environment.MachineName}").WithCleanStart(true).Build();
        using var connection = new MqttConnection(clientOptions, logger, (client, _, token) =>
            client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(Topics.TelemetryAll, MqttQualityOfServiceLevel.AtLeastOnce).Build(), token));
        connection.Client.ApplicationMessageReceivedAsync += e =>
        {
            try
            {
                if (MqttConnection.Deserialize<Telemetry>(e.ApplicationMessage) is { } t) _queue.Writer.TryWrite(t);
            }
            catch (System.Text.Json.JsonException ex)
            {
                logger.LogWarning("Ignoring unparseable telemetry: {Message}", ex.Message);
            }
            return Task.CompletedTask;
        };

        var connectLoop = connection.RunAsync(ct);
        try
        {
            await foreach (var t in _queue.Reader.ReadAllAsync(ct))
            {
                foreach (var transition in _pipeline.Process(t))
                {
                    if (_policy.Apply(transition) is { } alert) await RaiseAsync(alert, ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        await connectLoop;
    }

    private async Task WarmUpAsync(CancellationToken ct)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        await conn.OpenAsync(ct);

        var lastAlerts = await conn.QueryAsync<(string MachineId, string FaultType, DateTime Ts)>("""
            SELECT MachineId, FaultType, MAX(Ts) FROM dbo.Alerts
            WHERE Kind = 'Fault' AND Ts > DATEADD(second, -@cooldown, SYSUTCDATETIME())
            GROUP BY MachineId, FaultType
            """, new { cooldown = (int)options.AlertCooldown.TotalSeconds });
        foreach (var a in lastAlerts)
        {
            if (Enum.TryParse<FaultType>(a.FaultType, out var type))
                _policy.Seed(a.MachineId, type, new DateTimeOffset(a.Ts, TimeSpan.Zero));
        }

        var rows = await conn.QueryAsync<TelemetryRow>("""
            SELECT MessageId, MachineId, MachineType, Ts, State, Temperature, Pressure, Vibration, Rpm, LotId, GoodUnits, BadUnits
            FROM dbo.Telemetry WHERE Ts > DATEADD(minute, -@minutes, SYSUTCDATETIME()) ORDER BY Ts
            """, new { minutes = options.WarmUpMinutes });
        var count = 0;
        foreach (var row in rows)
        {
            _pipeline.Process(row.ToTelemetry()); // transitions ignored: no alerts for replayed data
            count++;
        }
        logger.LogInformation("FDC warmed up with {Count} samples", count);
    }

    private async Task RaiseAsync(Alert alert, CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(options.ConnectionString);
            await conn.ExecuteAsync(
                "INSERT INTO dbo.Alerts (MachineId, FaultType, Kind, Ts, Message) VALUES (@MachineId, @FaultType, @Kind, @Ts, @Message)",
                new { alert.MachineId, FaultType = alert.Type.ToString(), Kind = alert.Kind.ToString(), Ts = alert.Timestamp.UtcDateTime, alert.Message });
        }
        catch (SqlException ex)
        {
            logger.LogError("Failed to store alert {Message}: {Error}", alert.Message, ex.Message);
        }
        await notifier.SendAsync(alert, ct);
    }
}

internal sealed record TelemetryRow(
    Guid MessageId, string MachineId, string MachineType, DateTime Ts, string State,
    double Temperature, double Pressure, double Vibration, double Rpm, string? LotId, int GoodUnits, int BadUnits)
{
    public Telemetry ToTelemetry() => new(
        MessageId, MachineId, MachineType, new DateTimeOffset(DateTime.SpecifyKind(Ts, DateTimeKind.Utc)),
        Enum.Parse<E10State>(State), Temperature, Pressure, Vibration, Rpm, LotId, GoodUnits, BadUnits);
}
