using SmartFactory.Ingest;

IngestHost.Create(args).Run();

public static class IngestHost
{
    /// <summary>Shared by Program and the integration tests.</summary>
    public static IHost Create(string[] args, IDictionary<string, string?>? overrides = null)
    {
        var builder = Host.CreateApplicationBuilder(args);
        if (overrides is not null) builder.Configuration.AddInMemoryCollection(overrides);

        var config = builder.Configuration;
        var connectionString = config.GetConnectionString("Factory")
            ?? throw new InvalidOperationException("ConnectionStrings:Factory is not configured.");
        var options = config.GetSection(IngestOptions.SectionName).Get<IngestOptions>() ?? new IngestOptions();
        var mqtt = config.GetSection("Mqtt").Get<SmartFactory.Shared.MqttSettings>() ?? new SmartFactory.Shared.MqttSettings();

        builder.Services.AddHostedService(sp =>
            new IngestWorker(options, mqtt, connectionString, sp.GetRequiredService<ILogger<IngestWorker>>()));
        return builder.Build();
    }
}
