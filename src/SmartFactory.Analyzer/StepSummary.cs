using System.Data;
using Microsoft.Data.SqlClient;
using SmartFactory.Shared;

namespace SmartFactory.Analyzer;

/// <summary>Per-wafer, per-step statistics of one sensor: the "summary indicator" SPC/FDC watch in a fab.</summary>
public sealed record StepStat(
    string MachineId, string LotId, int WaferNo, string Step, string Sensor,
    int N, double Mean, double Std, double Min, double Max, double Slope,
    DateTimeOffset StartedAt, DateTimeOffset EndedAt);

/// <summary>
/// Streams telemetry and emits a wafer's step statistics when that wafer completes.
/// The first wafer seen per machine is dropped: it may have started before we were listening.
/// </summary>
public sealed class StepSummarizer
{
    private static readonly (string Name, Func<Telemetry, double> Value)[] Sensors =
    [
        ("Temperature", t => t.Temperature),
        ("Pressure", t => t.Pressure),
        ("Vibration", t => t.Vibration),
        ("Rpm", t => t.Rpm),
    ];

    private sealed class WaferBuffer(string lotId, int waferNo, bool skip)
    {
        public string LotId { get; } = lotId;
        public int WaferNo { get; } = waferNo;
        public bool Skip { get; } = skip;
        public List<Telemetry> Rows { get; } = [];
    }

    // null value = machine seen, no wafer in progress (the next wafer is complete from its start)
    private readonly Dictionary<string, WaferBuffer?> _machines = [];

    public IReadOnlyList<StepStat> Process(Telemetry t)
    {
        // Not processing (e.g. UnscheduledDown mid-wafer): keep the buffer, the wafer resumes later.
        if (t.WaferNo is not { } waferNo || t.LotId is null || t.Step is null) return [];

        var seen = _machines.TryGetValue(t.MachineId, out var buffer);
        if (buffer is null || buffer.LotId != t.LotId || buffer.WaferNo != waferNo)
        {
            buffer = new WaferBuffer(t.LotId, waferNo, skip: !seen);
            _machines[t.MachineId] = buffer;
        }
        buffer.Rows.Add(t);

        if (t.GoodUnits + t.BadUnits == 0) return [];
        _machines[t.MachineId] = null;
        return buffer.Skip ? [] : Summarize(t.MachineId, buffer);
    }

    private static List<StepStat> Summarize(string machineId, WaferBuffer wafer) =>
        wafer.Rows.GroupBy(r => r.Step!)
            .SelectMany(step => Sensors.Select(s => Stat(machineId, wafer, step.Key, s.Name, step.Select(r => (r.Timestamp, s.Value(r))).ToList())))
            .ToList();

    internal static StepStat Stat(string machineId, string lotId, int waferNo, string step, string sensor,
        IReadOnlyList<(DateTimeOffset Ts, double Value)> samples)
    {
        var n = samples.Count;
        var t0 = samples[0].Ts;
        var xs = samples.Select(p => (p.Ts - t0).TotalSeconds).ToArray();
        var ys = samples.Select(p => p.Value).ToArray();
        var mean = ys.Average();
        var std = Math.Sqrt(ys.Sum(y => (y - mean) * (y - mean)) / n); // population std: N=1 gives 0
        var xMean = xs.Average();
        var sxx = xs.Sum(x => (x - xMean) * (x - xMean));
        var slope = sxx == 0 ? 0 : xs.Zip(ys).Sum(p => (p.First - xMean) * (p.Second - mean)) / sxx; // least squares, per second
        return new StepStat(machineId, lotId, waferNo, step, sensor, n, mean, std, ys.Min(), ys.Max(), slope,
            t0, samples[^1].Ts);
    }

    private static StepStat Stat(string machineId, WaferBuffer wafer, string step, string sensor,
        IReadOnlyList<(DateTimeOffset, double)> samples) =>
        Stat(machineId, wafer.LotId, wafer.WaferNo, step, sensor, samples);
}

public static class StepSummaryStore
{
    /// <summary>Bulk-loads into a temp table, then upserts so a rewrite of the same key never duplicates.</summary>
    public static async Task WriteAsync(string connectionString, IReadOnlyCollection<StepStat> stats, CancellationToken ct)
    {
        var table = new DataTable();
        foreach (var (name, type) in new (string, Type)[]
                 {
                     ("MachineId", typeof(string)), ("LotId", typeof(string)), ("WaferNo", typeof(byte)),
                     ("Step", typeof(string)), ("Sensor", typeof(string)), ("N", typeof(int)),
                     ("Mean", typeof(double)), ("Std", typeof(double)), ("Min", typeof(double)), ("Max", typeof(double)),
                     ("Slope", typeof(double)), ("StartedAt", typeof(DateTime)), ("EndedAt", typeof(DateTime)),
                 })
        {
            table.Columns.Add(name, type);
        }
        foreach (var s in stats)
        {
            table.Rows.Add(s.MachineId, s.LotId, (byte)s.WaferNo, s.Step, s.Sensor, s.N, s.Mean, s.Std, s.Min, s.Max, s.Slope,
                s.StartedAt.UtcDateTime, s.EndedAt.UtcDateTime);
        }

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using (var create = new SqlCommand("SELECT TOP 0 * INTO #s FROM dbo.StepSummary", conn))
            await create.ExecuteNonQueryAsync(ct);
        using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#s" })
            await bulk.WriteToServerAsync(table, ct);
        await using var merge = new SqlCommand("""
            MERGE dbo.StepSummary AS t
            USING (SELECT DISTINCT * FROM #s) AS s
              ON t.MachineId = s.MachineId AND t.LotId = s.LotId AND t.WaferNo = s.WaferNo AND t.Step = s.Step AND t.Sensor = s.Sensor
            WHEN MATCHED THEN UPDATE SET N = s.N, Mean = s.Mean, Std = s.Std, Min = s.Min, Max = s.Max, Slope = s.Slope,
                                         StartedAt = s.StartedAt, EndedAt = s.EndedAt
            WHEN NOT MATCHED THEN INSERT VALUES (s.MachineId, s.LotId, s.WaferNo, s.Step, s.Sensor, s.N, s.Mean, s.Std,
                                                 s.Min, s.Max, s.Slope, s.StartedAt, s.EndedAt);
            DROP TABLE #s;
            """, conn);
        await merge.ExecuteNonQueryAsync(ct);
    }
}
