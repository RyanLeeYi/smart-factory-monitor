using SmartFactory.Shared;

namespace SmartFactory.Analyzer;

/// <summary>
/// Rule + statistics fault detection for one machine, against its recipe spec.
/// Returns the raw (un-debounced) set of faults the current window shows.
/// With <paramref name="contextAware"/> the rules account for normal process transients:
/// heater overshoot right after a lot starts and the vibration bump of a wafer transfer.
/// </summary>
public sealed class FaultDetector(MachineProfile profile, bool contextAware = true)
{
    public const int LotStartSettleSeconds = 30;
    public const double TransferAllowanceSigma = 3;

    public const int Window = 10;
    public const int StuckSamples = 10;
    public const double DriftSigma = 2.5;
    public const double SpikeSigma = 6;
    public const double DropSigma = 3;
    public const int DropSamples = 5;

    private readonly Queue<Telemetry> _window = new(Window);
    private string? _lotId;
    private int _secondsSinceLotStart = int.MaxValue;

    public IReadOnlySet<FaultType> Evaluate(Telemetry t)
    {
        if (_window.Count == Window) _window.Dequeue();
        _window.Enqueue(t);
        TrackLot(t);

        var faults = new HashSet<FaultType>();
        var stuck = StuckSensors();
        if (stuck.Count > 0) faults.Add(FaultType.SensorStuck);

        var settling = contextAware && _secondsSinceLotStart < LotStartSettleSeconds;
        if (!stuck.Contains(nameof(Telemetry.Temperature))
            && !settling
            && _window.Count == Window
            && _window.Average(x => x.Temperature) > profile.Temperature.Nominal + DriftSigma * profile.Temperature.Sigma)
            faults.Add(FaultType.TemperatureDrift);

        var transfer = contextAware && t.GoodUnits + t.BadUnits > 0;
        var spikeLimit = SpikeSigma + (transfer ? TransferAllowanceSigma : 0);
        if (t.Vibration > profile.Vibration.Nominal + spikeLimit * profile.Vibration.Sigma)
            faults.Add(FaultType.VibrationSpike);

        if (!stuck.Contains(nameof(Telemetry.Pressure))
            && _window.Count >= DropSamples
            && _window.Skip(_window.Count - DropSamples).Average(x => x.Pressure) < profile.Pressure.Nominal - DropSigma * profile.Pressure.Sigma)
            faults.Add(FaultType.PressureDrop);

        return faults;
    }

    private void TrackLot(Telemetry t)
    {
        if (t.LotId is not null && t.LotId != _lotId) _secondsSinceLotStart = 0;
        else if (_secondsSinceLotStart < int.MaxValue) _secondsSinceLotStart++;
        _lotId = t.LotId ?? _lotId;
    }

    private HashSet<string> StuckSensors()
    {
        var stuck = new HashSet<string>();
        if (_window.Count < StuckSamples) return stuck;
        // A live sensor always carries noise; identical consecutive readings mean a frozen signal.
        if (AllEqual(x => x.Temperature)) stuck.Add(nameof(Telemetry.Temperature));
        if (AllEqual(x => x.Pressure)) stuck.Add(nameof(Telemetry.Pressure));
        if (AllEqual(x => x.Vibration)) stuck.Add(nameof(Telemetry.Vibration));
        if (AllEqual(x => x.Rpm)) stuck.Add(nameof(Telemetry.Rpm));
        return stuck;
    }

    private bool AllEqual(Func<Telemetry, double> selector)
    {
        var first = selector(_window.Peek());
        return _window.All(x => selector(x) == first);
    }
}

public enum TransitionKind { Started, Cleared }

public sealed record FaultTransition(string MachineId, FaultType Type, TransitionKind Kind, DateTimeOffset Timestamp);

/// <summary>Debounce: a fault starts on the first raw hit and clears after N consecutive misses.</summary>
public sealed class FaultTracker
{
    public const int ClearAfterMisses = 10;

    private readonly Dictionary<FaultType, int> _active = [];

    public IReadOnlyList<FaultTransition> Update(string machineId, IReadOnlySet<FaultType> raw, DateTimeOffset ts)
    {
        var transitions = new List<FaultTransition>();
        foreach (var type in raw)
        {
            if (!_active.ContainsKey(type)) transitions.Add(new(machineId, type, TransitionKind.Started, ts));
            _active[type] = 0;
        }
        foreach (var type in _active.Keys.Except(raw).ToList())
        {
            var misses = _active[type] + 1;
            if (misses < ClearAfterMisses) { _active[type] = misses; continue; }
            _active.Remove(type);
            transitions.Add(new(machineId, type, TransitionKind.Cleared, ts));
        }
        return transitions;
    }
}

/// <summary>Runs detector + tracker for every machine.</summary>
public sealed class FdcPipeline(bool contextAware = true)
{
    private readonly Dictionary<string, (FaultDetector Detector, FaultTracker Tracker)> _machines = [];

    public IReadOnlyList<FaultTransition> Process(Telemetry t)
    {
        if (!_machines.TryGetValue(t.MachineId, out var m))
        {
            m = (new FaultDetector(MachineProfiles.For(t.MachineType), contextAware), new FaultTracker());
            _machines[t.MachineId] = m;
        }
        return m.Tracker.Update(t.MachineId, m.Detector.Evaluate(t), t.Timestamp);
    }
}
