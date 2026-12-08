using SmartFactory.Shared;

namespace SmartFactory.Analyzer;

/// <summary>One telemetry sample = one second of machine time.</summary>
public sealed record OeeSample(E10State State, int GoodUnits, int BadUnits);

public sealed record OeeResult(double Availability, double Performance, double Quality, int Good, int Bad)
{
    public double Oee => Availability * Performance * Quality;
}

public static class OeeCalculator
{
    /// <summary>
    /// Availability = Productive / planned time (planned excludes NonScheduled and ScheduledDown, per SEMI E10).
    /// Performance   = units x ideal cycle / Productive time, capped at 1.
    /// Quality       = good / units, 1 when nothing was produced.
    /// </summary>
    public static OeeResult Compute(IReadOnlyCollection<OeeSample> samples, double idealCycleSeconds)
    {
        var planned = samples.Count(s => s.State is not (E10State.NonScheduled or E10State.ScheduledDown));
        var productive = samples.Count(s => s.State == E10State.Productive);
        var good = samples.Sum(s => s.GoodUnits);
        var bad = samples.Sum(s => s.BadUnits);
        var units = good + bad;

        var availability = planned == 0 ? 0 : (double)productive / planned;
        var performance = productive == 0 ? 0 : Math.Min(1, units * idealCycleSeconds / productive);
        var quality = units == 0 ? 1 : (double)good / units;
        return new OeeResult(availability, performance, quality, good, bad);
    }
}
