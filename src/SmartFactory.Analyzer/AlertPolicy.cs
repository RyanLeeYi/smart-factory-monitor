using SmartFactory.Shared;

namespace SmartFactory.Analyzer;

public enum AlertKind { Fault, Recovery }

public sealed record Alert(string MachineId, FaultType Type, AlertKind Kind, DateTimeOffset Timestamp)
{
    public string Message => Kind == AlertKind.Fault
        ? $"[FDC] {MachineId} {Describe(Type)}"
        : $"[恢復] {MachineId} {Describe(Type)} 已解除";

    private static string Describe(FaultType type) => type switch
    {
        FaultType.TemperatureDrift => "溫度漂移（疑似加熱器老化）",
        FaultType.VibrationSpike => "震動突波（疑似零件鬆脫）",
        FaultType.PressureDrop => "腔體壓力下降（疑似真空洩漏）",
        FaultType.SensorStuck => "感測值卡死（疑似感測器故障）",
        _ => type.ToString(),
    };
}

/// <summary>
/// Turns fault transitions into alerts: one alert per machine+fault per cooldown,
/// and a recovery notice only for episodes that actually alerted.
/// </summary>
public sealed class AlertPolicy(TimeSpan cooldown)
{
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromMinutes(10);

    private readonly Dictionary<(string, FaultType), DateTimeOffset> _lastAlert = [];
    private readonly HashSet<(string, FaultType)> _alertedEpisodes = [];

    /// <summary>Restores cooldown state after a restart (from the Alerts table).</summary>
    public void Seed(string machineId, FaultType type, DateTimeOffset lastAlert) => _lastAlert[(machineId, type)] = lastAlert;

    public Alert? Apply(FaultTransition t)
    {
        var key = (t.MachineId, t.Type);
        if (t.Kind == TransitionKind.Cleared)
            return _alertedEpisodes.Remove(key) ? new Alert(t.MachineId, t.Type, AlertKind.Recovery, t.Timestamp) : null;

        if (_lastAlert.TryGetValue(key, out var last) && t.Timestamp - last < cooldown) return null;
        _lastAlert[key] = t.Timestamp;
        _alertedEpisodes.Add(key);
        return new Alert(t.MachineId, t.Type, AlertKind.Fault, t.Timestamp);
    }
}
