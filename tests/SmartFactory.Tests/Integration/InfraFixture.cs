using System.Text;
using System.Text.Json;
using Dapper;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using MQTTnet;
using MQTTnet.Protocol;
using SmartFactory.Shared;
using Testcontainers.MsSql;

namespace SmartFactory.Tests.Integration;

/// <summary>One MSSQL + one Mosquitto for all integration tests; each test uses its own database.</summary>
public sealed class InfraFixture : IAsyncLifetime
{
    public const string MosquittoConf = """
        listener 1883
        allow_anonymous true
        persistence false
        max_queued_messages 100000
        """;

    private readonly MsSqlContainer _sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    private readonly IContainer _mqtt = new ContainerBuilder("eclipse-mosquitto:2")
        .WithPortBinding(1883, true)
        .WithResourceMapping(Encoding.UTF8.GetBytes(MosquittoConf), FilePath.Of("/mosquitto/config/mosquitto.conf"))
        .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(1883))
        .Build();

    public string MqttHost => _mqtt.Hostname;
    public int MqttPort => _mqtt.GetMappedPublicPort(1883);

    public string ConnectionString(string database) =>
        new SqlConnectionStringBuilder(_sql.GetConnectionString()) { InitialCatalog = database }.ConnectionString;

    public Dictionary<string, string?> Settings(string database, params (string Key, string? Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Factory"] = ConnectionString(database),
            ["Mqtt:Host"] = MqttHost,
            ["Mqtt:Port"] = MqttPort.ToString(),
        };
        foreach (var (k, v) in extra) settings[k] = v;
        return settings;
    }

    public async Task<IMqttClient> PublisherAsync()
    {
        var client = new MqttClientFactory().CreateMqttClient();
        await client.ConnectAsync(MqttConnection.Options(new MqttSettings(MqttHost, MqttPort), $"pub-{Guid.NewGuid():N}").Build());
        return client;
    }

    public static Task PublishAsync<T>(IMqttClient client, string topic, T payload) =>
        client.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(JsonSerializer.SerializeToUtf8Bytes(payload, Json.Options))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build());

    public async Task<int> CountAsync(string database, string sql)
    {
        await using var conn = new SqlConnection(ConnectionString(database));
        try { return await conn.ExecuteScalarAsync<int>(sql); }
        catch (SqlException) { return -1; } // database or table not created yet
    }

    public static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, string what)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        throw new TimeoutException($"Timed out after {timeout.TotalSeconds}s waiting for: {what}");
    }

    public Task InitializeAsync() => Task.WhenAll(_sql.StartAsync(), _mqtt.StartAsync());

    public async Task DisposeAsync()
    {
        await _sql.DisposeAsync();
        await _mqtt.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class InfraCollection : ICollectionFixture<InfraFixture>
{
    public const string Name = "infra";
}
