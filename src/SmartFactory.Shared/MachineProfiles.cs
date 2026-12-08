namespace SmartFactory.Shared;

public sealed record SensorSpec(double Nominal, double Sigma);

/// <summary>One recipe step; <see cref="Fraction"/> is its share of a wafer's cycle time.</summary>
public sealed record RecipeStep(string Name, double Fraction);

public sealed record Recipe(string Id, IReadOnlyList<RecipeStep> Steps)
{
    /// <summary>Step running at <paramref name="progress"/> (0..1) through the wafer.</summary>
    public RecipeStep StepAt(double progress)
    {
        var end = 0.0;
        foreach (var step in Steps)
        {
            end += step.Fraction;
            if (progress < end) return step;
        }
        return Steps[^1];
    }
}

/// <summary>Recipe-level spec of a machine type: the "known good" values FDC compares against.</summary>
public sealed record MachineProfile(
    string Type,
    SensorSpec Temperature,
    SensorSpec Pressure,
    SensorSpec Vibration,
    SensorSpec Rpm,
    double IdealCycleSeconds,
    Recipe Recipe);

public static class MachineProfiles
{
    // Units: temperature C, pressure mTorr (Etch/CVD) or kPa (Litho), vibration mm/s, rpm.
    public static readonly MachineProfile Etch = new("Etch", new(60, 0.5), new(50, 0.8), new(2.0, 0.2), new(300, 3), 10,
        new("ETCH-STD-01", [new("Stabilize", 0.2), new("MainEtch", 0.5), new("OverEtch", 0.2), new("Purge", 0.1)]));
    public static readonly MachineProfile Cvd = new("CVD", new(400, 1.5), new(2000, 15), new(1.5, 0.15), new(20, 0.5), 12,
        new("CVD-STD-01", [new("Stabilize", 0.2), new("Deposition", 0.6), new("Purge", 0.2)]));
    public static readonly MachineProfile Litho = new("Litho", new(23, 0.05), new(101.3, 0.3), new(0.5, 0.05), new(1500, 10), 8,
        new("LITHO-STD-01", [new("Align", 0.3), new("Expose", 0.5), new("Unload", 0.2)]));

    public static readonly IReadOnlyList<MachineProfile> All = [Etch, Cvd, Litho];

    public static MachineProfile For(string type) =>
        All.FirstOrDefault(p => p.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown machine type '{type}'", nameof(type));
}
