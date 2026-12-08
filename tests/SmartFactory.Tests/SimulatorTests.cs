using SmartFactory.Eval;
using SmartFactory.Shared;
using SmartFactory.Simulator;
using static SmartFactory.Tests.TestData;

namespace SmartFactory.Tests;

public sealed class SimulatorTests
{
    private static SimulatorEngine Engine(int seed = 7, bool randomFaults = false) =>
        new(new SimulatorOptions { Seed = seed, RandomFaults = randomFaults });

    [Fact]
    public void DefaultFleet_IsSixNamedMachines() =>
        Assert.Equal(["CVD-01", "CVD-02", "ETCH-01", "ETCH-02", "LITHO-01", "LITHO-02"], Engine().MachineIds.Order());

    [Fact]
    public void LargeFleet_HasUniqueIds() =>
        Assert.Equal(300, new SimulatorEngine(new SimulatorOptions { MachineCount = 300, Seed = 1 }).MachineIds.Distinct().Count());

    [Fact]
    public void SameSeed_ProducesSameSignal()
    {
        var (a, b) = (Engine(3, true), Engine(3, true));
        var sa = Enumerable.Range(0, 300).SelectMany(s => a.Tick(T0.AddSeconds(s)).Telemetry).Select(t => (t.Temperature, t.State)).ToList();
        var sb = Enumerable.Range(0, 300).SelectMany(s => b.Tick(T0.AddSeconds(s)).Telemetry).Select(t => (t.Temperature, t.State)).ToList();
        Assert.Equal(sa, sb);
    }

    [Fact]
    public void Lot_Has25Wafers_AndTelemetryCountsMatch()
    {
        var engine = Engine();
        var lots = new List<LotCompleted>();
        var units = 0;
        for (var s = 0; s < 3600; s++)
        {
            var tick = engine.Tick(T0.AddSeconds(s));
            lots.AddRange(tick.Lots.Where(l => l.MachineId == "ETCH-01"));
            units += tick.Telemetry.Where(t => t.MachineId == "ETCH-01").Sum(t => t.GoodUnits + t.BadUnits);
        }
        Assert.NotEmpty(lots);
        Assert.All(lots, l => Assert.Equal(MachineSim.WafersPerLot, l.Good + l.Bad));
        Assert.True(units >= lots.Count * MachineSim.WafersPerLot);
    }

    [Fact]
    public void FaultLowersYield()
    {
        static double Yield(bool faulted)
        {
            var machine = new MachineSim("ETCH-01", MachineProfiles.Etch, new Random(11));
            int good = 0, total = 0;
            for (var s = 0; s < 100_000; s++)
            {
                var now = T0.AddSeconds(s);
                if (faulted && machine.Fault is null) machine.TryInjectFault(FaultType.PressureDrop, now, TimeSpan.FromHours(1));
                var (t, _) = machine.Step(now);
                good += t.GoodUnits;
                total += t.GoodUnits + t.BadUnits;
            }
            return (double)good / total;
        }
        Assert.InRange(Yield(faulted: false), 0.96, 1.0);
        Assert.InRange(Yield(faulted: true), 0.76, 0.84);
    }

    [Theory]
    [InlineData("NOPE-01", 60, 1.0, InjectResult.UnknownMachine)]
    [InlineData("ETCH-01", 0, 1.0, InjectResult.InvalidDuration)]
    [InlineData("ETCH-01", 60, 0.0, InjectResult.InvalidSeverity)]
    [InlineData("ETCH-01", 60, 1.0, InjectResult.Ok)]
    public void Inject_ValidatesInput(string machine, int seconds, double severity, InjectResult expected) =>
        Assert.Equal(expected, Engine().Inject(machine, FaultType.VibrationSpike, TimeSpan.FromSeconds(seconds), T0, severity));

    [Fact]
    public void Inject_Twice_IsRejected_AndRecordedOnce()
    {
        var engine = Engine();
        Assert.Equal(InjectResult.Ok, engine.Inject("ETCH-01", FaultType.SensorStuck, TimeSpan.FromMinutes(1), T0));
        Assert.Equal(InjectResult.AlreadyFaulted, engine.Inject("ETCH-01", FaultType.PressureDrop, TimeSpan.FromMinutes(1), T0));
        Assert.Single(engine.History);
        Assert.Single(engine.ActiveFaults(T0));
    }
}

public sealed class EvaluationTests
{
    [Fact]
    public void Fdc_MeetsTargets_OnOneSimulatedDay()
    {
        var scores = FdcEvaluation.Run(TimeSpan.FromHours(24), seed: 42);
        Assert.All(scores, s =>
        {
            Assert.True(s.Injected > 50, $"{s.Type}: too few episodes ({s.Injected})");
            Assert.True(s.Recall >= 0.9, $"{s.Type}: recall {s.Recall:P1}");
            Assert.True(s.Precision >= 0.8, $"{s.Type}: precision {s.Precision:P1}");
        });
    }
}

public sealed class ProcessContextTests
{
    [Fact]
    public void Wafers_FollowRecipeSteps_AndCountOneTo25()
    {
        var engine = new SimulatorEngine(new SimulatorOptions { Seed = 7, RandomFaults = false });
        var rows = new List<Telemetry>();
        for (var s = 0; s < 3600; s++)
            rows.AddRange(engine.Tick(T0.AddSeconds(s)).Telemetry.Where(t => t.MachineId == "ETCH-01"));

        var recipe = MachineProfiles.Etch.Recipe;
        var stepNames = recipe.Steps.Select(x => x.Name).ToList();
        Assert.All(rows.Where(r => r.State != E10State.Productive),
            r => Assert.True(r.RecipeId is null && r.Step is null && r.WaferNo is null));

        var productive = rows.Where(r => r.State == E10State.Productive).ToList();
        Assert.All(productive, r => Assert.Equal(recipe.Id, r.RecipeId));

        // Each complete lot numbers its wafers 1..25 in order.
        var lots = productive.GroupBy(r => r.LotId).Where(g => g.Any(r => r.WaferNo == MachineSim.WafersPerLot)
                                                              && g.First().WaferNo == 1).ToList();
        Assert.NotEmpty(lots);
        foreach (var lot in lots)
            Assert.Equal(Enumerable.Range(1, MachineSim.WafersPerLot), lot.Select(r => r.WaferNo!.Value).Distinct());

        // Within a wafer: steps appear in recipe order, durations match fractions (+-1 s).
        foreach (var wafer in productive.GroupBy(r => (r.LotId, r.WaferNo)))
        {
            var order = wafer.Select(r => stepNames.IndexOf(r.Step!)).ToList();
            Assert.Equal(order.OrderBy(i => i), order);
            // A breakdown stalls the wafer mid-step; only uninterrupted wafers have clean durations.
            var total = wafer.Count();
            if (wafer.Key.WaferNo == 1) continue; // lot-start second carries no progress
            if ((wafer.Last().Timestamp - wafer.First().Timestamp).TotalSeconds != total - 1) continue;
            foreach (var step in recipe.Steps)
                // 1.5 s: at 1 Hz the wafer-change second is shared by two wafers.
                Assert.True(Math.Abs(wafer.Count(r => r.Step == step.Name) - step.Fraction * total) <= 1.5,
                    $"{wafer.Key} {step.Name}: {string.Join(",", wafer.Select(r => r.Step))}");
        }
    }
}
