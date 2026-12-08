using Dapper;
using Microsoft.Data.SqlClient;
using SmartFactory.Shared;

namespace SmartFactory.Analyzer;

/// <summary>
/// Every few seconds, aggregates each finished minute of raw telemetry into OeeMinute (upsert),
/// and periodically deletes raw telemetry older than the retention window.
/// </summary>
public sealed class OeeWorker(AnalyzerOptions options, ILogger<OeeWorker> logger) : BackgroundService
{
    /// <summary>Late messages (redelivery, slow ingest) still land in their minute before it is closed.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);

    private DateTime? _nextMinute;
    private DateTime _nextRetention = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Db.EnsureSchemaAsync(options.ConnectionString, logger, ct);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.OeeIntervalSeconds));
        do
        {
            try
            {
                await AggregateAsync(ct);
                if (DateTime.UtcNow >= _nextRetention)
                {
                    await PurgeAsync(ct);
                    _nextRetention = DateTime.UtcNow.AddHours(1);
                }
            }
            catch (SqlException ex)
            {
                logger.LogError("OEE job failed: {Message}", ex.Message);
            }
        } while (await WaitAsync(timer, ct));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task AggregateAsync(CancellationToken ct)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        await conn.OpenAsync(ct);

        _nextMinute ??= await StartMinuteAsync(conn);
        if (_nextMinute is null) return;

        var lastClosed = Floor(DateTime.UtcNow - Grace).AddMinutes(-1);
        while (_nextMinute <= lastClosed && !ct.IsCancellationRequested)
        {
            var minute = _nextMinute.Value;
            var rows = await conn.QueryAsync<(string MachineId, string MachineType, string State, int GoodUnits, int BadUnits)>(
                "SELECT MachineId, MachineType, State, GoodUnits, BadUnits FROM dbo.Telemetry WHERE Ts >= @from AND Ts < @to",
                new { from = minute, to = minute.AddMinutes(1) });

            var results = rows.GroupBy(r => (r.MachineId, r.MachineType)).Select(g =>
            {
                var samples = g.Select(r => new OeeSample(Enum.Parse<E10State>(r.State), r.GoodUnits, r.BadUnits)).ToList();
                var oee = OeeCalculator.Compute(samples, MachineProfiles.For(g.Key.MachineType).IdealCycleSeconds);
                return new { g.Key.MachineId, Minute = minute, oee.Availability, oee.Performance, oee.Quality, oee.Oee, oee.Good, oee.Bad };
            }).ToList();

            if (results.Count > 0)
            {
                await conn.ExecuteAsync("""
                    MERGE dbo.OeeMinute AS t
                    USING (SELECT @MachineId AS MachineId, @Minute AS Minute) AS s
                    ON t.MachineId = s.MachineId AND t.Minute = s.Minute
                    WHEN MATCHED THEN UPDATE SET Availability = @Availability, Performance = @Performance, Quality = @Quality, Oee = @Oee, Good = @Good, Bad = @Bad
                    WHEN NOT MATCHED THEN INSERT (MachineId, Minute, Availability, Performance, Quality, Oee, Good, Bad)
                        VALUES (@MachineId, @Minute, @Availability, @Performance, @Quality, @Oee, @Good, @Bad);
                    """, results);
            }
            _nextMinute = minute.AddMinutes(1);
        }
    }

    /// <summary>Resume after the last aggregated minute; on a fresh DB start at the oldest data (max one hour back).</summary>
    private static async Task<DateTime?> StartMinuteAsync(SqlConnection conn)
    {
        var last = await conn.ExecuteScalarAsync<DateTime?>("SELECT MAX(Minute) FROM dbo.OeeMinute");
        if (last is not null) return last.Value.AddMinutes(1);
        var first = await conn.ExecuteScalarAsync<DateTime?>("SELECT MIN(Ts) FROM dbo.Telemetry");
        if (first is null) return null;
        var floor = Floor(DateTime.UtcNow).AddHours(-1);
        return Floor(first.Value) < floor ? floor : Floor(first.Value);
    }

    private async Task PurgeAsync(CancellationToken ct)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        await conn.OpenAsync(ct);
        var cutoff = DateTime.UtcNow.AddDays(-options.RawRetentionDays);
        int deleted, total = 0;
        do
        {
            // Small batches keep locks short while ingest keeps writing.
            deleted = await conn.ExecuteAsync("DELETE TOP (5000) FROM dbo.Telemetry WHERE Ts < @cutoff", new { cutoff });
            total += deleted;
        } while (deleted > 0 && !ct.IsCancellationRequested);
        if (total > 0) logger.LogInformation("Retention removed {Count} telemetry rows older than {Cutoff:u}", total, cutoff);
    }

    private static DateTime Floor(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
}
