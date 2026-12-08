using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartFactory.Shared;

/// <summary>SEMI E10 equipment states.</summary>
public enum E10State { Productive, Standby, Engineering, ScheduledDown, UnscheduledDown, NonScheduled }

public enum FaultType { TemperatureDrift, VibrationSpike, PressureDrop, SensorStuck }

public sealed record Telemetry(
    Guid MessageId,
    string MachineId,
    string MachineType,
    DateTimeOffset Timestamp,
    E10State State,
    double Temperature,
    double Pressure,
    double Vibration,
    double Rpm,
    string? LotId,
    int GoodUnits,
    int BadUnits,
    string? RecipeId = null,
    string? Step = null,
    int? WaferNo = null);

public sealed record LotCompleted(
    Guid MessageId,
    string MachineId,
    string LotId,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    int Good,
    int Bad);

public static class Topics
{
    public const string TelemetryAll = "factory/+/telemetry";
    public const string LotAll = "factory/+/lot";
    public static string Telemetry(string machineId) => $"factory/{machineId}/telemetry";
    public static string Lot(string machineId) => $"factory/{machineId}/lot";
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
}
