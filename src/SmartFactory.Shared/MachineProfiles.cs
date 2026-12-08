namespace SmartFactory.Shared;

public sealed record SensorSpec(double Nominal, double Sigma);

/// <summary>Recipe-level spec of a machine type: the "known good" values FDC compares against.</summary>
public sealed record MachineProfile(
    string Type,
    SensorSpec Temperature,
    SensorSpec Pressure,
    SensorSpec Vibration,
    SensorSpec Rpm,
    double IdealCycleSeconds);

public static class MachineProfiles
{
    // Units: temperature C, pressure mTorr (Etch/CVD) or kPa (Litho), vibration mm/s, rpm.
    public static readonly MachineProfile Etch = new("Etch", new(60, 0.5), new(50, 0.8), new(2.0, 0.2), new(300, 3), 10);
    public static readonly MachineProfile Cvd = new("CVD", new(400, 1.5), new(2000, 15), new(1.5, 0.15), new(20, 0.5), 12);
    public static readonly MachineProfile Litho = new("Litho", new(23, 0.05), new(101.3, 0.3), new(0.5, 0.05), new(1500, 10), 8);

    public static readonly IReadOnlyList<MachineProfile> All = [Etch, Cvd, Litho];

    public static MachineProfile For(string type) =>
        All.FirstOrDefault(p => p.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown machine type '{type}'", nameof(type));
}
