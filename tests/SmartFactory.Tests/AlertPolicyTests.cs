using SmartFactory.Analyzer;
using SmartFactory.Shared;
using static SmartFactory.Tests.TestData;

namespace SmartFactory.Tests;

public sealed class AlertPolicyTests
{
    private static FaultTransition Started(int minute, string machine = "ETCH-01", FaultType type = FaultType.VibrationSpike) =>
        new(machine, type, TransitionKind.Started, T0.AddMinutes(minute));

    private static FaultTransition Cleared(int minute, string machine = "ETCH-01", FaultType type = FaultType.VibrationSpike) =>
        new(machine, type, TransitionKind.Cleared, T0.AddMinutes(minute));

    [Fact]
    public void FaultThenClear_SendsAlertThenRecovery()
    {
        var policy = new AlertPolicy(AlertPolicy.DefaultCooldown);
        Assert.Equal(AlertKind.Fault, policy.Apply(Started(0))!.Kind);
        Assert.Equal(AlertKind.Recovery, policy.Apply(Cleared(1))!.Kind);
    }

    [Fact]
    public void RepeatWithinCooldown_IsSuppressed_AndGetsNoRecovery()
    {
        var policy = new AlertPolicy(AlertPolicy.DefaultCooldown);
        policy.Apply(Started(0));
        policy.Apply(Cleared(1));
        Assert.Null(policy.Apply(Started(5)));
        Assert.Null(policy.Apply(Cleared(6)));
    }

    [Fact]
    public void RepeatAfterCooldown_AlertsAgain()
    {
        var policy = new AlertPolicy(AlertPolicy.DefaultCooldown);
        policy.Apply(Started(0));
        policy.Apply(Cleared(1));
        Assert.NotNull(policy.Apply(Started(10)));
    }

    [Fact]
    public void CooldownIsPerMachineAndFaultType()
    {
        var policy = new AlertPolicy(AlertPolicy.DefaultCooldown);
        policy.Apply(Started(0));
        Assert.NotNull(policy.Apply(Started(1, machine: "ETCH-02")));
        Assert.NotNull(policy.Apply(Started(1, type: FaultType.PressureDrop)));
    }

    [Fact]
    public void SeededCooldown_SuppressesAlertAfterRestart()
    {
        var policy = new AlertPolicy(AlertPolicy.DefaultCooldown);
        policy.Seed("ETCH-01", FaultType.VibrationSpike, T0);
        Assert.Null(policy.Apply(Started(3)));
    }
}
