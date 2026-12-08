using SmartFactory.Analyzer;
using SmartFactory.Shared;
using SmartFactory.Simulator;

namespace SmartFactory.Eval;

public sealed record ClassScore(FaultType Type, int Injected, int Detected, int Detections, int TruePositiveDetections, double MeanLatencySeconds)
{
    public double Recall => Injected == 0 ? 0 : (double)Detected / Injected;
    public double Precision => Detections == 0 ? 0 : (double)TruePositiveDetections / Detections;
}

/// <summary>
/// Runs the simulator offline with random faults and scores the FDC pipeline against the
/// injected episodes. A detection counts when it has the same machine and type and starts
/// inside [fault start, fault end + tolerance].
/// </summary>
public static class FdcEvaluation
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(30);

    public static IReadOnlyList<ClassScore> Run(TimeSpan simulated, int seed, bool contextAware = true, int machines = 6)
    {
        var engine = new SimulatorEngine(new SimulatorOptions
        {
            MachineCount = machines,
            RandomFaults = true,
            MeanFaultIntervalSeconds = 600,
            Seed = seed,
        });
        var pipeline = new FdcPipeline(contextAware);
        var detections = new List<FaultTransition>();
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        for (var s = 0; s < (int)simulated.TotalSeconds; s++)
        {
            foreach (var t in engine.Tick(start.AddSeconds(s)).Telemetry)
                detections.AddRange(pipeline.Process(t).Where(x => x.Kind == TransitionKind.Started));
        }
        return Score(engine.History, detections);
    }

    public static IReadOnlyList<ClassScore> Score(IReadOnlyList<FaultEpisode> injected, IReadOnlyList<FaultTransition> detections)
    {
        bool Matches(FaultEpisode e, FaultTransition d) =>
            e.MachineId == d.MachineId && e.Type == d.Type && d.Timestamp >= e.StartedAt && d.Timestamp <= e.EndsAt + Tolerance;

        return Enum.GetValues<FaultType>().Select(type =>
        {
            var episodes = injected.Where(e => e.Type == type).ToList();
            var dets = detections.Where(d => d.Type == type).ToList();
            var latencies = episodes
                .Select(e => dets.Where(d => Matches(e, d)).Select(d => (d.Timestamp - e.StartedAt).TotalSeconds).DefaultIfEmpty(-1).Min())
                .Where(l => l >= 0)
                .ToList();
            var truePositives = dets.Count(d => episodes.Any(e => Matches(e, d)));
            return new ClassScore(type, episodes.Count, latencies.Count, dets.Count, truePositives,
                latencies.Count == 0 ? 0 : latencies.Average());
        }).ToList();
    }
}
