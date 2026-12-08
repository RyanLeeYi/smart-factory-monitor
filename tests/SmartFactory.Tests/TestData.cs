using SmartFactory.Shared;

namespace SmartFactory.Tests;

internal static class TestData
{
    public static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A healthy Etch sample with deterministic small noise so no sensor looks stuck.</summary>
    public static Telemetry Etch(int second, Func<Telemetry, Telemetry>? change = null, string lotId = "L1")
    {
        var p = MachineProfiles.Etch;
        var wiggle = (second % 3 - 1) * 0.3; // -0.3, 0, +0.3 sigma
        var t = new Telemetry(Guid.NewGuid(), "ETCH-01", "Etch", T0.AddSeconds(second), E10State.Productive,
            p.Temperature.Nominal + wiggle * p.Temperature.Sigma,
            p.Pressure.Nominal + wiggle * p.Pressure.Sigma,
            p.Vibration.Nominal + wiggle * p.Vibration.Sigma,
            p.Rpm.Nominal + wiggle * p.Rpm.Sigma,
            lotId, 0, 0);
        return change is null ? t : change(t);
    }
}
