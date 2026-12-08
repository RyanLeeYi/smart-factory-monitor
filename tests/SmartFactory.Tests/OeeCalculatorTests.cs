using SmartFactory.Analyzer;
using SmartFactory.Shared;

namespace SmartFactory.Tests;

public sealed class OeeCalculatorTests
{
    private const double Ideal = 10; // seconds per wafer

    private static List<OeeSample> Minute(int productive, E10State other, int good, int bad)
    {
        var samples = Enumerable.Repeat(new OeeSample(E10State.Productive, 0, 0), productive)
            .Concat(Enumerable.Repeat(new OeeSample(other, 0, 0), 60 - productive)).ToList();
        for (var i = 0; i < good; i++) samples[i] = samples[i] with { GoodUnits = 1 };
        for (var i = 0; i < bad; i++) samples[good + i] = samples[good + i] with { BadUnits = 1 };
        return samples;
    }

    [Fact]
    public void PerfectMinute_Is100Percent()
    {
        var r = OeeCalculator.Compute(Minute(60, E10State.Productive, good: 6, bad: 0), Ideal);
        Assert.Equal(1, r.Oee, 6);
    }

    [Fact]
    public void FifteenSecondsDown_Availability75()
    {
        var r = OeeCalculator.Compute(Minute(45, E10State.UnscheduledDown, good: 4, bad: 0), Ideal);
        Assert.Equal(0.75, r.Availability, 6);
        Assert.Equal(40.0 / 45, r.Performance, 6);
    }

    [Fact]
    public void RunningSlow_LowersPerformance()
    {
        var r = OeeCalculator.Compute(Minute(60, E10State.Productive, good: 3, bad: 0), Ideal);
        Assert.Equal(0.5, r.Performance, 6);
    }

    [Fact]
    public void Scrap_LowersQuality()
    {
        var r = OeeCalculator.Compute(Minute(60, E10State.Productive, good: 4, bad: 2), Ideal);
        Assert.Equal(4.0 / 6, r.Quality, 6);
        Assert.Equal(4.0 / 6, r.Oee, 6);
    }

    [Fact]
    public void ScheduledDown_IsNotPlannedTime()
    {
        var r = OeeCalculator.Compute(Minute(30, E10State.ScheduledDown, good: 3, bad: 0), Ideal);
        Assert.Equal(1, r.Availability, 6);
    }

    [Fact]
    public void NoOutput_QualityIsOne_PerformanceIsZero()
    {
        var r = OeeCalculator.Compute(Minute(60, E10State.Productive, good: 0, bad: 0), Ideal);
        Assert.Equal(1, r.Quality);
        Assert.Equal(0, r.Performance);
    }

    [Fact]
    public void AllStopped_IsZero_NotNaN()
    {
        var r = OeeCalculator.Compute(Minute(0, E10State.NonScheduled, good: 0, bad: 0), Ideal);
        Assert.Equal(0, r.Oee);
        Assert.False(double.IsNaN(r.Oee));
    }
}
