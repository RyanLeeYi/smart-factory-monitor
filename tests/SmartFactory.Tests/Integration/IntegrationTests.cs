using Microsoft.Extensions.Hosting;
using SmartFactory.Shared;
using SmartFactory.Simulator;
using Xunit.Abstractions;

namespace SmartFactory.Tests.Integration;

[Collection(InfraCollection.Name)]
[Trait("Category", "Integration")]
public sealed class IntegrationTests(InfraFixture infra, ITestOutputHelper output)
{
    private static Telemetry Sample(Guid id, int i) =>
        new(id, "ETCH-01", "Etch", DateTimeOffset.UtcNow.AddMilliseconds(i), E10State.Productive, 60, 50, 2, 300, null, 0, 0);

    [Fact]
    public async Task Ingest_SurvivesRestart_WithoutLossOrDuplicates()
    {
        const string db = "ingest_reliability";
        const string count = "SELECT COUNT(*) FROM dbo.Telemetry";
        var settings = infra.Settings(db, ("Ingest:ClientId", "ingest-it"));
        using var publisher = await infra.PublisherAsync();
        var topic = Topics.Telemetry("ETCH-01");

        using (var first = IngestHost.Create([], settings))
        {
            await first.StartAsync();
            // Shared subscriptions drop messages until a member exists, so probe with one fixed id until it lands.
            var probe = Sample(Guid.NewGuid(), 0);
            await InfraFixture.WaitUntilAsync(async () =>
            {
                await InfraFixture.PublishAsync(publisher, topic, probe);
                return await infra.CountAsync(db, count) == 1;
            }, TimeSpan.FromSeconds(60), "ingest subscribed");

            var batch1 = Enumerable.Range(1, 100).Select(i => Sample(Guid.NewGuid(), i)).ToList();
            foreach (var t in batch1) await InfraFixture.PublishAsync(publisher, topic, t);
            await InfraFixture.WaitUntilAsync(async () => await infra.CountAsync(db, count) == 101, TimeSpan.FromSeconds(30), "first 100 rows");
            await first.StopAsync();

            // While ingest is down: 100 new messages plus 50 redeliveries of already-stored ids.
            foreach (var t in Enumerable.Range(101, 100).Select(i => Sample(Guid.NewGuid(), i))) await InfraFixture.PublishAsync(publisher, topic, t);
            foreach (var t in batch1.Take(50)) await InfraFixture.PublishAsync(publisher, topic, t);
        }

        using var second = IngestHost.Create([], settings);
        await second.StartAsync();
        await InfraFixture.WaitUntilAsync(async () => await infra.CountAsync(db, count) >= 201, TimeSpan.FromSeconds(30), "queued messages after restart");
        await Task.Delay(2000); // give any stray duplicate a chance to show up
        Assert.Equal(201, await infra.CountAsync(db, count));
        await second.StopAsync();
    }

    [Fact]
    public async Task Analyzer_AlertsWithinFiveSeconds_OfInjectedSpike()
    {
        const string db = "analyzer_latency";
        using var host = AnalyzerHost.Create([], infra.Settings(db));
        await host.StartAsync();
        using var publisher = await infra.PublisherAsync();

        var engine = new SimulatorEngine(new SimulatorOptions { Seed = 5 });
        using var stop = new CancellationTokenSource();
        var publishing = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                foreach (var t in engine.Tick(DateTimeOffset.UtcNow).Telemetry)
                    await InfraFixture.PublishAsync(publisher, Topics.Telemetry(t.MachineId), t);
            } while (await timer.WaitForNextTickAsync(stop.Token).AsTask().ContinueWith(t => !t.IsCanceled && t.Result));
        });

        const string alertQuery = "SELECT COUNT(*) FROM dbo.Alerts WHERE MachineId = 'ETCH-01' AND FaultType = 'VibrationSpike' AND Kind = 'Fault'";
        // Let the analyzer create its schema, warm up and subscribe.
        await InfraFixture.WaitUntilAsync(async () => await infra.CountAsync(db, alertQuery) == 0, TimeSpan.FromSeconds(60), "analyzer schema");
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await infra.CountAsync(db, alertQuery));

        var injectedAt = DateTime.UtcNow;
        Assert.Equal(InjectResult.Ok, engine.Inject("ETCH-01", FaultType.VibrationSpike, TimeSpan.FromSeconds(30), DateTimeOffset.UtcNow));
        await InfraFixture.WaitUntilAsync(async () => await infra.CountAsync(db, alertQuery) > 0, TimeSpan.FromSeconds(15), "spike alert");
        var latency = DateTime.UtcNow - injectedAt;
        output.WriteLine($"Alert latency: {latency.TotalMilliseconds:F0} ms");
        Assert.True(latency < TimeSpan.FromSeconds(5), $"latency {latency.TotalSeconds:F1}s");

        stop.Cancel();
        await publishing;
        await host.StopAsync();
    }
}
