using System.Text.Json.Serialization;
using SmartFactory.Shared;
using SmartFactory.Simulator;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.Configure<SimulatorOptions>(builder.Configuration.GetSection(SimulatorOptions.SectionName));
builder.Services.AddSingleton(builder.Configuration.GetSection("Mqtt").Get<MqttSettings>() ?? new MqttSettings());
builder.Services.AddSingleton(sp =>
    new SimulatorEngine(builder.Configuration.GetSection(SimulatorOptions.SectionName).Get<SimulatorOptions>() ?? new SimulatorOptions()));
builder.Services.AddSingleton<PublishStats>();
builder.Services.AddHostedService<SimulatorWorker>();

var app = builder.Build();

app.MapGet("/machines", (SimulatorEngine engine) => engine.MachineIds.Order());

app.MapGet("/faults", (SimulatorEngine engine) => engine.ActiveFaults(DateTimeOffset.UtcNow));

app.MapPost("/faults", (FaultRequest request, SimulatorEngine engine) =>
{
    if (string.IsNullOrWhiteSpace(request.MachineId) || request.Type is not { } type || !Enum.IsDefined(type))
        return Results.BadRequest(new { error = "machineId and a valid type are required" });

    var result = engine.Inject(request.MachineId, type, TimeSpan.FromSeconds(request.DurationSeconds ?? 120), DateTimeOffset.UtcNow, request.Severity ?? 1);
    return result switch
    {
        InjectResult.Ok => Results.Accepted(value: new { request.MachineId, type, durationSeconds = request.DurationSeconds ?? 120 }),
        InjectResult.UnknownMachine => Results.NotFound(new { error = $"unknown machine '{request.MachineId}'" }),
        InjectResult.AlreadyFaulted => Results.Conflict(new { error = "machine already has an active fault" }),
        InjectResult.InvalidSeverity => Results.BadRequest(new { error = "severity must be in (0, 1]" }),
        _ => Results.BadRequest(new { error = "durationSeconds must be between 1 and 3600" }),
    };
});

app.MapGet("/stats", (PublishStats stats, SimulatorEngine engine) =>
    new { machines = engine.MachineIds.Count, published = stats.Published, dropped = stats.Dropped });

app.Run();

public sealed record FaultRequest(string? MachineId, FaultType? Type, int? DurationSeconds, double? Severity);
