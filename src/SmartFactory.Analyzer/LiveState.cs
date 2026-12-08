using System.Globalization;
using SmartFactory.Shared;
using StackExchange.Redis;

namespace SmartFactory.Analyzer;

/// <summary>Keeps only the newest telemetry per machine between Redis flushes.</summary>
public sealed class LatestTelemetry
{
    private readonly Lock _lock = new();
    private Dictionary<string, Telemetry> _latest = [];

    public void Add(Telemetry t)
    {
        lock (_lock)
        {
            if (!_latest.TryGetValue(t.MachineId, out var current) || t.Timestamp >= current.Timestamp)
                _latest[t.MachineId] = t;
        }
    }

    public IReadOnlyCollection<Telemetry> Drain()
    {
        lock (_lock)
        {
            var drained = _latest;
            _latest = [];
            return drained.Values;
        }
    }
}

/// <summary>
/// Writes the latest state per machine to Redis once a second, one hash per field (field = MachineId),
/// so the "current state" panel never queries the database that ingest is writing into.
/// </summary>
public sealed class LiveStateWorker(LatestTelemetry latest, IConfiguration config, ILogger<LiveStateWorker> logger) : BackgroundService
{
    public const string KeyPrefix = "live:";

    /// <summary>
    /// First entry of every hash. Grafana's transpose turns the first column's value into the column header,
    /// so this makes the panel's columns read State, Temperature, ... instead of losing a machine.
    /// ponytail: relies on Redis keeping insertion order, which holds while the hash stays a listpack
    /// (hash-max-listpack-entries is raised to 4096 in compose/k8s); past that, switch to RediSearch FT.SEARCH.
    /// </summary>
    public const string HeaderField = "_";

    private static readonly (string Field, Func<Telemetry, RedisValue> Value)[] Fields =
    [
        ("State", t => t.State.ToString()),
        ("LotId", t => t.LotId ?? ""),
        ("Step", t => t.Step ?? ""),
        ("WaferNo", t => t.WaferNo?.ToString(CultureInfo.InvariantCulture) ?? ""),
        ("Temperature", t => Math.Round(t.Temperature, 2)),
        ("Pressure", t => Math.Round(t.Pressure, 2)),
        ("Vibration", t => Math.Round(t.Vibration, 2)),
        ("Rpm", t => Math.Round(t.Rpm, 1)),
        ("Ts", t => t.Timestamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
    ];

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var endpoint = config["Redis:Connection"]!;
        // AbortOnConnectFail=false: returns immediately and keeps reconnecting in the background.
        await using var redis = await ConnectionMultiplexer.ConnectAsync(
            new ConfigurationOptions { EndPoints = { endpoint }, AbortOnConnectFail = false });
        var db = redis.GetDatabase();
        var wasDown = false;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            var rows = latest.Drain();
            if (rows.Count == 0) continue;
            try
            {
                await Task.WhenAll(Fields.Select(f => db.HashSetAsync(
                    KeyPrefix + f.Field,
                    [new HashEntry(HeaderField, f.Field), .. rows.Select(t => new HashEntry(t.MachineId, f.Value(t)))])));
                if (wasDown) logger.LogInformation("Redis is back, live state resumed");
                wasDown = false;
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                // Dropping this second is fine: the next second carries fresher values anyway.
                if (!wasDown) logger.LogWarning("Redis unavailable, live state paused: {Message}", ex.Message);
                wasDown = true;
            }
        }
    }
}
