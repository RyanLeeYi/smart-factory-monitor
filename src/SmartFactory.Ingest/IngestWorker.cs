using System.Data;
using System.Text.Json;
using System.Threading.Channels;
using Dapper;
using Microsoft.Data.SqlClient;
using MQTTnet;
using MQTTnet.Protocol;
using SmartFactory.Shared;

namespace SmartFactory.Ingest;

public sealed class IngestOptions
{
    public const string SectionName = "Ingest";
    public string? ClientId { get; init; }
    public int BatchSize { get; init; } = 500;
    public int FlushMilliseconds { get; init; } = 100;
    public uint SessionExpirySeconds { get; init; } = 3600;
}

/// <summary>
/// MQTT -> MSSQL with at-least-once semantics: a message is ACKed only after its
/// row is committed, so a crash before the commit makes the broker redeliver it.
/// Redeliveries are absorbed by the IGNORE_DUP_KEY unique index on MessageId.
/// </summary>
public sealed class IngestWorker(
    IngestOptions options,
    MqttSettings mqtt,
    string connectionString,
    ILogger<IngestWorker> logger) : BackgroundService
{
    private const string ShareGroup = "$share/ingest/";

    private readonly Channel<Received> _queue = Channel.CreateUnbounded<Received>();

    private sealed record Received(Telemetry? Telemetry, LotCompleted? Lot, MqttApplicationMessageReceivedEventArgs Args);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Db.EnsureSchemaAsync(connectionString, logger, ct);

        var clientId = options.ClientId ?? $"ingest-{Environment.MachineName}";
        var clientOptions = MqttConnection.Options(mqtt, clientId)
            .WithCleanStart(false) // persistent session: broker queues QoS 1 messages while we are down
            .WithSessionExpiryInterval(options.SessionExpirySeconds)
            .WithReceiveMaximum(1000) // allow enough un-ACKed messages in flight to fill a batch
            .Build();

        using var connection = new MqttConnection(clientOptions, logger, SubscribeAsync);
        connection.Client.ApplicationMessageReceivedAsync += OnMessageAsync;

        var connectLoop = connection.RunAsync(ct);
        try { await WriteLoopAsync(ct); }
        catch (OperationCanceledException) { }
        await connectLoop;
    }

    private static async Task SubscribeAsync(IMqttClient client, MqttClientConnectResult result, CancellationToken ct)
    {
        if (result.IsSessionPresent) return; // subscriptions survive in the persistent session
        var subscribe = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(ShareGroup + Topics.TelemetryAll, MqttQualityOfServiceLevel.AtLeastOnce)
            .WithTopicFilter(ShareGroup + Topics.LotAll, MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();
        await client.SubscribeAsync(subscribe, ct);
    }

    private async Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        e.AutoAcknowledge = false;
        try
        {
            var topic = e.ApplicationMessage.Topic;
            Received received = topic.EndsWith("/lot", StringComparison.Ordinal)
                ? new(null, MqttConnection.Deserialize<LotCompleted>(e.ApplicationMessage) ?? throw new JsonException("empty"), e)
                : new(MqttConnection.Deserialize<Telemetry>(e.ApplicationMessage) ?? throw new JsonException("empty"), null, e);
            await _queue.Writer.WriteAsync(received);
        }
        catch (JsonException ex)
        {
            // Poison message: ACK it so it does not block the queue forever.
            logger.LogWarning("Dropping unparseable message on {Topic}: {Message}", e.ApplicationMessage.Topic, ex.Message);
            await e.AcknowledgeAsync(CancellationToken.None);
        }
    }

    private async Task WriteLoopAsync(CancellationToken ct)
    {
        var batch = new List<Received>(options.BatchSize);
        while (await _queue.Reader.WaitToReadAsync(ct))
        {
            using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
            window.CancelAfter(options.FlushMilliseconds);
            try
            {
                while (batch.Count < options.BatchSize)
                {
                    if (_queue.Reader.TryRead(out var item)) batch.Add(item);
                    else await _queue.Reader.WaitToReadAsync(window.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

            await FlushWithRetryAsync(batch, ct);
            batch.Clear();
        }
    }

    private async Task FlushWithRetryAsync(IReadOnlyList<Received> batch, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await WriteAsync(batch, ct);
                break;
            }
            catch (SqlException ex)
            {
                // Not ACKed yet, so nothing is lost; keep retrying with backoff.
                logger.LogError("DB write failed (attempt {Attempt}, {Count} messages): {Message}", attempt, batch.Count, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, attempt * 2)), ct);
            }
        }
        foreach (var item in batch)
        {
            try { await item.Args.AcknowledgeAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Connection dropped after commit: the broker redelivers and the unique index dedupes.
                logger.LogDebug("ACK failed: {Message}", ex.Message);
            }
        }
    }

    private async Task WriteAsync(IReadOnlyList<Received> batch, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        var telemetry = batch.Where(b => b.Telemetry is not null).Select(b => b.Telemetry!).ToList();
        if (telemetry.Count > 0)
        {
            using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "dbo.Telemetry" };
            await bulk.WriteToServerAsync(ToTable(telemetry), ct);
        }

        var lots = batch.Where(b => b.Lot is not null).Select(b => b.Lot!).ToList();
        if (lots.Count > 0)
        {
            await conn.ExecuteAsync("""
                INSERT INTO dbo.Lots (MessageId, MachineId, LotId, StartedAt, CompletedAt, Good, Bad)
                VALUES (@MessageId, @MachineId, @LotId, @StartedAt, @CompletedAt, @Good, @Bad)
                """,
                lots.Select(l => new { l.MessageId, l.MachineId, l.LotId, StartedAt = l.StartedAt.UtcDateTime, CompletedAt = l.CompletedAt.UtcDateTime, l.Good, l.Bad }));
        }
    }

    private static DataTable ToTable(IEnumerable<Telemetry> rows)
    {
        var table = new DataTable();
        table.Columns.Add("MessageId", typeof(Guid));
        table.Columns.Add("MachineId", typeof(string));
        table.Columns.Add("MachineType", typeof(string));
        table.Columns.Add("Ts", typeof(DateTime));
        table.Columns.Add("State", typeof(string));
        table.Columns.Add("Temperature", typeof(double));
        table.Columns.Add("Pressure", typeof(double));
        table.Columns.Add("Vibration", typeof(double));
        table.Columns.Add("Rpm", typeof(double));
        table.Columns.Add("LotId", typeof(string));
        table.Columns.Add("GoodUnits", typeof(int));
        table.Columns.Add("BadUnits", typeof(int));
        table.Columns.Add("RecipeId", typeof(string));
        table.Columns.Add("Step", typeof(string));
        table.Columns.Add("WaferNo", typeof(byte));
        foreach (var t in rows)
        {
            table.Rows.Add(t.MessageId, t.MachineId, t.MachineType, t.Timestamp.UtcDateTime, t.State.ToString(),
                t.Temperature, t.Pressure, t.Vibration, t.Rpm, (object?)t.LotId ?? DBNull.Value, t.GoodUnits, t.BadUnits,
                (object?)t.RecipeId ?? DBNull.Value, (object?)t.Step ?? DBNull.Value,
                t.WaferNo is { } w ? (byte)w : DBNull.Value);
        }
        return table;
    }
}
