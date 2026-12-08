using SmartFactory.Analyzer;
using SmartFactory.Shared;
using static SmartFactory.Tests.TestData;

namespace SmartFactory.Tests;

public sealed class FdcTests
{
    private static readonly MachineProfile P = MachineProfiles.Etch;

    /// <summary>Feeds 40 healthy seconds (past the lot-start settle period), then the given samples.</summary>
    private static IReadOnlySet<FaultType> Run(IEnumerable<Telemetry> samples)
    {
        var detector = new FaultDetector(P);
        IReadOnlySet<FaultType> last = new HashSet<FaultType>();
        foreach (var t in Enumerable.Range(0, 40).Select(s => Etch(s)).Concat(samples)) last = detector.Evaluate(t);
        return last;
    }

    [Fact]
    public void HealthySignal_RaisesNothing() =>
        Assert.Empty(Run(Enumerable.Range(40, 60).Select(s => Etch(s))));

    [Fact]
    public void TemperatureRampAbove2_5Sigma_IsDrift() =>
        Assert.Contains(FaultType.TemperatureDrift,
            Run(Enumerable.Range(40, 10).Select(s => Etch(s, t => t with { Temperature = P.Temperature.Nominal + 3 * P.Temperature.Sigma + (s % 2) * 0.01 }))));

    [Fact]
    public void SingleWarmSample_IsNotDrift() =>
        Assert.DoesNotContain(FaultType.TemperatureDrift,
            Run([Etch(40, t => t with { Temperature = P.Temperature.Nominal + 5 * P.Temperature.Sigma })]));

    [Fact]
    public void VibrationAbove6Sigma_IsSpike() =>
        Assert.Contains(FaultType.VibrationSpike,
            Run([Etch(40, t => t with { Vibration = P.Vibration.Nominal + 7 * P.Vibration.Sigma })]));

    [Fact]
    public void TransferBump_IsNotSpike() =>
        Assert.DoesNotContain(FaultType.VibrationSpike,
            Run([Etch(40, t => t with { Vibration = P.Vibration.Nominal + 7 * P.Vibration.Sigma, GoodUnits = 1 })]));

    [Fact]
    public void PressureMeanBelow3Sigma_IsDrop() =>
        Assert.Contains(FaultType.PressureDrop,
            Run(Enumerable.Range(40, 5).Select(s => Etch(s, t => t with { Pressure = P.Pressure.Nominal - 4 * P.Pressure.Sigma + s * 0.001 }))));

    [Fact]
    public void OneLowPressureSample_IsNotDrop() =>
        Assert.DoesNotContain(FaultType.PressureDrop,
            Run([Etch(40, t => t with { Pressure = P.Pressure.Nominal - 4 * P.Pressure.Sigma })]));

    [Fact]
    public void TenIdenticalReadings_IsStuck_AndSuppressesDriftOnThatSensor()
    {
        var frozen = P.Temperature.Nominal + 3 * P.Temperature.Sigma;
        var faults = Run(Enumerable.Range(40, 10).Select(s => Etch(s, t => t with { Temperature = frozen })));
        Assert.Contains(FaultType.SensorStuck, faults);
        Assert.DoesNotContain(FaultType.TemperatureDrift, faults);
    }

    [Fact]
    public void NineIdenticalReadings_IsNotStuck() =>
        Assert.DoesNotContain(FaultType.SensorStuck,
            Run(Enumerable.Range(40, 9).Select(s => Etch(s, t => t with { Temperature = 61.234 }))));

    [Fact]
    public void LotStartOvershoot_IsNotDrift_WhenContextAware()
    {
        var detector = new FaultDetector(P);
        IReadOnlySet<FaultType> faults = new HashSet<FaultType>();
        for (var s = 0; s < 15; s++)
            faults = detector.Evaluate(Etch(s, t => t with { Temperature = P.Temperature.Nominal + 3 * P.Temperature.Sigma + s * 0.001 }, lotId: "L2"));
        Assert.DoesNotContain(FaultType.TemperatureDrift, faults);
    }

    [Fact]
    public void Tracker_StartsOnFirstHit_ClearsAfterTenMisses()
    {
        var tracker = new FaultTracker();
        var hit = new HashSet<FaultType> { FaultType.VibrationSpike };
        var none = new HashSet<FaultType>();

        var started = tracker.Update("M", hit, T0);
        Assert.Equal(TransitionKind.Started, Assert.Single(started).Kind);

        for (var i = 1; i < FaultTracker.ClearAfterMisses; i++) Assert.Empty(tracker.Update("M", none, T0.AddSeconds(i)));
        var cleared = tracker.Update("M", none, T0.AddSeconds(10));
        Assert.Equal(TransitionKind.Cleared, Assert.Single(cleared).Kind);
    }

    [Fact]
    public void Tracker_HitDuringClearing_KeepsFaultActive()
    {
        var tracker = new FaultTracker();
        var hit = new HashSet<FaultType> { FaultType.VibrationSpike };
        var none = new HashSet<FaultType>();
        tracker.Update("M", hit, T0);
        for (var i = 1; i < 9; i++) tracker.Update("M", none, T0.AddSeconds(i));
        Assert.Empty(tracker.Update("M", hit, T0.AddSeconds(9))); // no second "Started"
        for (var i = 10; i < 19; i++) Assert.Empty(tracker.Update("M", none, T0.AddSeconds(i)));
    }
}
