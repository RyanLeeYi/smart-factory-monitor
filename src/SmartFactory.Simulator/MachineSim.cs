using SmartFactory.Shared;

namespace SmartFactory.Simulator;

/// <summary>Severity 0..1 scales how strongly the fault shows up; mild faults can be missed.</summary>
public sealed record ActiveFault(FaultType Type, DateTimeOffset StartedAt, DateTimeOffset EndsAt, double Severity);

/// <summary>
/// One simulated machine. Each <see cref="Step"/> is one second of process time.
/// Pure logic: all randomness comes from the injected <see cref="Random"/>.
/// </summary>
public sealed class MachineSim(string id, MachineProfile profile, Random rng)
{
    public const int WafersPerLot = 25;
    public const double NormalYield = 0.98;
    public const double FaultYield = 0.80;
    public const double BreakdownPerSecond = 1.0 / 3600;
    public const double SpikeProbability = 0.7;
    /// <summary>Normal process nuisance: heater overshoot at lot start, vibration bump on wafer transfer.</summary>
    public const double LotStartOvershootSigma = 4;
    public const double OvershootDecaySeconds = 8;
    public const double TransferBumpSigma = 3;

    private E10State _state = E10State.Standby;
    private int _stateSecondsLeft = 3;
    private string? _lotId;
    private int _lotSeq;
    private int _lotGood;
    private int _lotBad;
    private DateTimeOffset _lotStartedAt;
    private double _progress;
    private double _speed = 1;
    private double? _stuckTemperature;
    private double _lastTemperature = profile.Temperature.Nominal;
    private int _secondsSinceLotStart = int.MaxValue;
    private bool _transferThisSecond;

    public string Id { get; } = id;
    public MachineProfile Profile { get; } = profile;
    public ActiveFault? Fault { get; private set; }
    public E10State State => _state;

    public bool TryInjectFault(FaultType type, DateTimeOffset now, TimeSpan duration, double severity = 1)
    {
        if (Fault is not null && now < Fault.EndsAt) return false;
        Fault = new ActiveFault(type, now, now + duration, Math.Clamp(severity, 0, 1));
        _stuckTemperature = type == FaultType.SensorStuck ? _lastTemperature : null;
        return true;
    }

    public (Telemetry Telemetry, LotCompleted? Lot) Step(DateTimeOffset now)
    {
        if (Fault is not null && now >= Fault.EndsAt)
        {
            Fault = null;
            _stuckTemperature = null;
        }

        _transferThisSecond = false;
        if (_secondsSinceLotStart < int.MaxValue) _secondsSinceLotStart++;
        var (good, bad, lot) = AdvanceState(now);
        // The lot's last wafer finished during this second: report it as still processing that lot.
        var state = lot is null ? _state : E10State.Productive;
        var lotId = lot?.LotId ?? _lotId;
        var (recipeId, step, waferNo) = state == E10State.Productive ? Context(good + bad > 0) : (null, null, null);
        var telemetry = new Telemetry(
            Guid.NewGuid(), Id, Profile.Type, now, state,
            Temperature(now), Pressure(now), Vibration(), Sample(Profile.Rpm),
            lotId, good, bad, recipeId, step, waferNo);
        return (telemetry, lot);
    }

    /// <summary>A wafer-completion second belongs to the finished wafer's last step.</summary>
    private (string?, string?, int?) Context(bool waferCompleted)
    {
        var recipe = Profile.Recipe;
        var done = _lotGood + _lotBad;
        return waferCompleted
            ? (recipe.Id, recipe.Steps[^1].Name, done)
            : (recipe.Id, recipe.StepAt(_progress - _speed / Profile.IdealCycleSeconds / 2).Name, done + 1); // mid-second progress
    }

    private (int Good, int Bad, LotCompleted? Lot) AdvanceState(DateTimeOffset now)
    {
        switch (_state)
        {
            case E10State.Standby or E10State.UnscheduledDown:
                if (--_stateSecondsLeft > 0) return (0, 0, null);
                if (_state == E10State.UnscheduledDown && _lotId is not null)
                {
                    _state = E10State.Productive; // resume the interrupted lot
                    return (0, 0, null);
                }
                StartLot(now);
                return (0, 0, null);

            case E10State.Productive:
                if (rng.NextDouble() < BreakdownPerSecond)
                {
                    _state = E10State.UnscheduledDown;
                    _stateSecondsLeft = rng.Next(30, 91);
                    return (0, 0, null);
                }
                return ProcessWafer(now);

            default:
                return (0, 0, null);
        }
    }

    private void StartLot(DateTimeOffset now)
    {
        _state = E10State.Productive;
        _lotId = $"{Id}-L{++_lotSeq:D4}";
        _lotGood = _lotBad = 0;
        _lotStartedAt = now;
        _progress = 0;
        _speed = 0.85 + rng.NextDouble() * 0.15; // real tools rarely run at ideal speed
        _secondsSinceLotStart = 0;
    }

    private (int Good, int Bad, LotCompleted? Lot) ProcessWafer(DateTimeOffset now)
    {
        _progress += _speed / Profile.IdealCycleSeconds;
        if (_progress < 1) return (0, 0, null);
        _progress -= 1;
        _transferThisSecond = true;

        var yield = Fault is null ? NormalYield : FaultYield;
        var isGood = rng.NextDouble() < yield;
        if (isGood) _lotGood++; else _lotBad++;
        var (good, bad) = isGood ? (1, 0) : (0, 1);

        if (_lotGood + _lotBad < WafersPerLot) return (good, bad, null);

        var lot = new LotCompleted(Guid.NewGuid(), Id, _lotId!, _lotStartedAt, now, _lotGood, _lotBad);
        _lotId = null;
        _state = E10State.Standby;
        _stateSecondsLeft = rng.Next(5, 21);
        return (good, bad, lot);
    }

    private double Temperature(DateTimeOffset now)
    {
        if (_stuckTemperature is { } stuck) return stuck;
        var value = Sample(Profile.Temperature);
        if (_secondsSinceLotStart < 60)
            value += LotStartOvershootSigma * Profile.Temperature.Sigma * Math.Exp(-_secondsSinceLotStart / OvershootDecaySeconds);
        if (Fault?.Type == FaultType.TemperatureDrift)
            value += 0.1 * Fault.Severity * Profile.Temperature.Sigma * Elapsed(now); // heater ageing: slow ramp
        _lastTemperature = value;
        return value;
    }

    private double Pressure(DateTimeOffset now)
    {
        var value = Sample(Profile.Pressure);
        if (Fault?.Type == FaultType.PressureDrop)
            value -= 0.3 * Fault.Severity * Profile.Pressure.Sigma * Elapsed(now); // chamber leak
        return value;
    }

    private double Vibration()
    {
        var value = Sample(Profile.Vibration);
        if (_transferThisSecond) value += TransferBumpSigma * Profile.Vibration.Sigma; // robot hand-off
        if (Fault?.Type == FaultType.VibrationSpike && rng.NextDouble() < SpikeProbability)
            value += 8 * Fault.Severity * Profile.Vibration.Sigma; // loose part
        return value;
    }

    private double Elapsed(DateTimeOffset now) => (now - Fault!.StartedAt).TotalSeconds;

    private double Sample(SensorSpec spec) => spec.Nominal + Gaussian() * spec.Sigma;

    private double Gaussian()
    {
        // Box-Muller
        var u1 = 1.0 - rng.NextDouble();
        var u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }
}
