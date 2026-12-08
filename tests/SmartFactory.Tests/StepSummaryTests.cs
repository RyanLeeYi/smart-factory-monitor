using SmartFactory.Analyzer;
using SmartFactory.Shared;
using static SmartFactory.Tests.TestData;

namespace SmartFactory.Tests;

public sealed class StepSummaryTests
{
    private static int _second;

    private static Telemetry Row(string lot, int wafer, string step, double temp, bool completes = false, E10State state = E10State.Productive) =>
        Etch(_second++) with
        {
            State = state, LotId = lot, Temperature = temp, GoodUnits = completes ? 1 : 0,
            RecipeId = state == E10State.Productive ? "ETCH-STD-01" : null,
            Step = state == E10State.Productive ? step : null,
            WaferNo = state == E10State.Productive ? wafer : null,
        };

    /// <summary>A partial first wafer (ignored), then wafer 2 with known temperatures.</summary>
    private static List<StepStat> RunWafer(StepSummarizer s, IEnumerable<Telemetry> wafer2)
    {
        Assert.Empty(s.Process(Row("L1", 1, "Purge", 0, completes: true)));
        return wafer2.SelectMany(s.Process).ToList();
    }

    [Fact]
    public void FirstWaferAfterStart_IsNotEmitted()
    {
        var s = new StepSummarizer();
        Assert.Empty(s.Process(Row("L1", 1, "MainEtch", 60)));
        Assert.Empty(s.Process(Row("L1", 1, "Purge", 60, completes: true)));
    }

    [Fact]
    public void CompletedWafer_HasCorrectStatsPerStep()
    {
        var stats = RunWafer(new StepSummarizer(),
        [
            Row("L1", 2, "Stabilize", 10),
            Row("L1", 2, "MainEtch", 1),
            Row("L1", 2, "MainEtch", 3),
            Row("L1", 2, "MainEtch", 5),
            Row("L1", 2, "Purge", 7, completes: true),
        ]);

        Assert.Equal(3 * 4, stats.Count); // 3 steps x 4 sensors
        var main = stats.Single(x => x.Step == "MainEtch" && x.Sensor == "Temperature");
        Assert.Equal((3, 3.0, 1.0, 5.0), (main.N, main.Mean, main.Min, main.Max));
        Assert.Equal(Math.Sqrt(8.0 / 3), main.Std, 9);
        Assert.Equal(2.0, main.Slope, 9); // +2 per second
        Assert.Equal(("L1", 2), (main.LotId, main.WaferNo));

        var single = stats.Single(x => x.Step == "Stabilize" && x.Sensor == "Temperature");
        Assert.Equal((1, 10.0, 0.0, 0.0), (single.N, single.Mean, single.Std, single.Slope));
    }

    [Fact]
    public void WaferInterruptedByBreakdown_StillEmitsOneCompleteResult()
    {
        var stats = RunWafer(new StepSummarizer(),
        [
            Row("L1", 2, "MainEtch", 1),
            Row("L1", 2, "", 99, state: E10State.UnscheduledDown),
            Row("L1", 2, "", 99, state: E10State.UnscheduledDown),
            Row("L1", 2, "MainEtch", 3),
            Row("L1", 2, "Purge", 7, completes: true),
        ]);

        var main = stats.Single(x => x.Step == "MainEtch" && x.Sensor == "Temperature");
        Assert.Equal((2, 2.0), (main.N, main.Mean)); // down-time samples excluded, both halves kept
        Assert.Single(stats, x => x.Step == "Purge" && x.Sensor == "Temperature");
    }
}

public sealed class LatestTelemetryTests
{
    [Fact]
    public void KeepsOnlyNewestPerMachine_WithinOneFlush()
    {
        var latest = new LatestTelemetry();
        latest.Add(Etch(1) with { Temperature = 1 });
        latest.Add(Etch(3) with { Temperature = 3 });
        latest.Add(Etch(2) with { Temperature = 2 }); // late, older sample must not win
        latest.Add(Etch(1) with { MachineId = "ETCH-02" });

        var drained = latest.Drain();
        Assert.Equal(2, drained.Count);
        Assert.Equal(3, drained.Single(t => t.MachineId == "ETCH-01").Temperature);
        Assert.Empty(latest.Drain()); // drained means the next flush starts empty
    }
}
