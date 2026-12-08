using SmartFactory.Eval;

var hours = args.Length > 0 && int.TryParse(args[0], out var h) ? h : 24;
var seed = args.Length > 1 && int.TryParse(args[1], out var s) ? s : 42;

Console.WriteLine($"FDC evaluation: 6 machines, {hours} simulated hours, seed {seed}");
foreach (var (label, contextAware) in new[] { ("Naive rules", false), ("Context-aware rules", true) })
{
    Console.WriteLine();
    Console.WriteLine($"### {label}");
    Console.WriteLine();
    Console.WriteLine("| Fault | Injected | Recall | Precision | Mean latency (s) |");
    Console.WriteLine("|---|---:|---:|---:|---:|");
    foreach (var c in FdcEvaluation.Run(TimeSpan.FromHours(hours), seed, contextAware))
        Console.WriteLine($"| {c.Type} | {c.Injected} | {c.Recall:P1} | {c.Precision:P1} | {c.MeanLatencySeconds:F1} |");
}
