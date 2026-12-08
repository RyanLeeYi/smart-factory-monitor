using SmartFactory.Analyzer;
using SmartFactory.Shared;

AnalyzerHost.Create(args).Run();

public sealed class AnalyzerOptions
{
    public required string ConnectionString { get; init; }
    public int RawRetentionDays { get; init; } = 7;
    public int OeeIntervalSeconds { get; init; } = 15;
    public int WarmUpMinutes { get; init; } = 5;
    public TimeSpan AlertCooldown { get; init; } = AlertPolicy.DefaultCooldown;
}

public static class AnalyzerHost
{
    /// <summary>Shared by Program and the integration tests.</summary>
    public static IHost Create(string[] args, IDictionary<string, string?>? overrides = null)
    {
        var builder = Host.CreateApplicationBuilder(args);
        if (overrides is not null) builder.Configuration.AddInMemoryCollection(overrides);
        var config = builder.Configuration;

        var options = new AnalyzerOptions
        {
            ConnectionString = config.GetConnectionString("Factory")
                ?? throw new InvalidOperationException("ConnectionStrings:Factory is not configured."),
            RawRetentionDays = config.GetValue("Retention:RawDays", 7),
            OeeIntervalSeconds = config.GetValue("Analyzer:OeeIntervalSeconds", 15),
            WarmUpMinutes = config.GetValue("Analyzer:WarmUpMinutes", 5),
            AlertCooldown = TimeSpan.FromMinutes(config.GetValue("Analyzer:AlertCooldownMinutes", 10.0)),
        };
        if (options.RawRetentionDays < 1) throw new InvalidOperationException("Retention:RawDays must be >= 1.");

        var line = config.GetSection(LineOptions.SectionName).Get<LineOptions>() ?? new LineOptions();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(config.GetSection("Mqtt").Get<MqttSettings>() ?? new MqttSettings());
        if (line.IsConfigured)
        {
            builder.Services.AddSingleton(line);
            builder.Services.AddHttpClient<IAlertNotifier, LineNotifier>();
        }
        else
        {
            builder.Services.AddSingleton<IAlertNotifier, LogNotifier>();
        }
        builder.Services.AddSingleton<LatestTelemetry>();
        if (!string.IsNullOrWhiteSpace(config["Redis:Connection"])) builder.Services.AddHostedService<LiveStateWorker>();
        builder.Services.AddHostedService<FdcWorker>();
        builder.Services.AddHostedService<OeeWorker>();
        return builder.Build();
    }
}
