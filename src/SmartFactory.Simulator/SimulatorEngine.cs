using SmartFactory.Shared;

namespace SmartFactory.Simulator;

public sealed class SimulatorOptions
{
    public const string SectionName = "Simulator";
    public int MachineCount { get; init; } = 6;
    public bool RandomFaults { get; init; }
    public double MeanFaultIntervalSeconds { get; init; } = 1200;
    public int MinFaultSeconds { get; init; } = 60;
    public int MaxFaultSeconds { get; init; } = 180;
    /// <summary>Random faults get a severity in [MinSeverity, 1].</summary>
    public double MinSeverity { get; init; } = 0.4;
    public int? Seed { get; init; }
    public int TickMilliseconds { get; init; } = 1000;
}

public sealed record FaultEpisode(string MachineId, FaultType Type, DateTimeOffset StartedAt, DateTimeOffset EndsAt, double Severity = 1);

public sealed record SimulatorTick(IReadOnlyList<Telemetry> Telemetry, IReadOnlyList<LotCompleted> Lots);

/// <summary>All machines plus fault injection. Thread-safe; the clock is supplied by the caller.</summary>
public sealed class SimulatorEngine
{
    private readonly object _gate = new();
    private readonly Random _rng;
    private readonly SimulatorOptions _options;
    private readonly Dictionary<string, MachineSim> _machines;
    private readonly List<FaultEpisode> _history = [];

    public SimulatorEngine(SimulatorOptions options)
    {
        if (options.MachineCount < 1) throw new ArgumentOutOfRangeException(nameof(options), "MachineCount must be >= 1");
        _options = options;
        _rng = options.Seed is { } seed ? new Random(seed) : new Random();
        _machines = CreateMachines(options.MachineCount, _rng).ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyCollection<string> MachineIds => _machines.Keys;

    /// <summary>Every fault ever injected: the ground truth for FDC evaluation.</summary>
    public IReadOnlyList<FaultEpisode> History
    {
        get { lock (_gate) return [.. _history]; }
    }

    public IReadOnlyList<FaultEpisode> ActiveFaults(DateTimeOffset now)
    {
        lock (_gate)
            return _machines.Values
                .Where(m => m.Fault is { } f && now < f.EndsAt)
                .Select(m => new FaultEpisode(m.Id, m.Fault!.Type, m.Fault.StartedAt, m.Fault.EndsAt, m.Fault.Severity))
                .ToList();
    }

    public InjectResult Inject(string machineId, FaultType type, TimeSpan duration, DateTimeOffset now, double severity = 1)
    {
        if (severity is <= 0 or > 1) return InjectResult.InvalidSeverity;
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromHours(1)) return InjectResult.InvalidDuration;
        lock (_gate)
        {
            if (!_machines.TryGetValue(machineId, out var machine)) return InjectResult.UnknownMachine;
            if (!machine.TryInjectFault(type, now, duration, severity)) return InjectResult.AlreadyFaulted;
            _history.Add(new FaultEpisode(machine.Id, type, now, now + duration, severity));
            return InjectResult.Ok;
        }
    }

    public SimulatorTick Tick(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_options.RandomFaults) InjectRandomFaults(now);
            var telemetry = new List<Telemetry>(_machines.Count);
            var lots = new List<LotCompleted>();
            foreach (var machine in _machines.Values)
            {
                var (t, lot) = machine.Step(now);
                telemetry.Add(t);
                if (lot is not null) lots.Add(lot);
            }
            return new SimulatorTick(telemetry, lots);
        }
    }

    private void InjectRandomFaults(DateTimeOffset now)
    {
        var p = 1.0 / _options.MeanFaultIntervalSeconds;
        foreach (var machine in _machines.Values)
        {
            if (machine.Fault is { } f && now < f.EndsAt) continue;
            if (_rng.NextDouble() >= p) continue;
            var type = (FaultType)_rng.Next(Enum.GetValues<FaultType>().Length);
            var duration = TimeSpan.FromSeconds(_rng.Next(_options.MinFaultSeconds, _options.MaxFaultSeconds + 1));
            var severity = _options.MinSeverity + _rng.NextDouble() * (1 - _options.MinSeverity);
            if (machine.TryInjectFault(type, now, duration, severity))
                _history.Add(new FaultEpisode(machine.Id, type, now, now + duration, severity));
        }
    }

    private static IEnumerable<MachineSim> CreateMachines(int count, Random rng)
    {
        var profiles = MachineProfiles.All;
        var perType = (count + profiles.Count - 1) / profiles.Count;
        var width = Math.Max(2, perType.ToString().Length);
        for (var i = 0; i < count; i++)
        {
            var profile = profiles[i / perType];
            var number = (i % perType + 1).ToString().PadLeft(width, '0');
            // Each machine gets its own Random so one machine's draws never shift another's.
            yield return new MachineSim($"{profile.Type.ToUpperInvariant()}-{number}", profile, new Random(rng.Next()));
        }
    }
}

public enum InjectResult { Ok, UnknownMachine, AlreadyFaulted, InvalidDuration, InvalidSeverity }
