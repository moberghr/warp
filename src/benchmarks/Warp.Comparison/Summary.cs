using System.Globalization;
using System.Text;

namespace Warp.Comparison;

/// <summary>One table per job kind: a row per measurement, a column per engine, each cell the median of the runs and their range.</summary>
internal static class Summary
{
    private static readonly (string Label, Func<RunResult, double?> Value, string Format)[] Rows =
    [
        ("Time to drain (s)", x => x.DrainSeconds, "0.0"),
        ("Jobs/s, first job to last", x => x.JobsPerSecondFirstToLast, "N0"),
        ("Jobs/s, p10 to p90", x => x.JobsPerSecondP10ToP90, "N0"),
        ("Statements per job", x => x.StatementsPerJob, "0.00"),
        ("Commits per job", x => x.CommitsPerJob, "0.00"),
        ("WAL per job (bytes)", x => x.WalBytesPerJob, "N0"),
        ("Database time per job (ms)", x => x.DbMsPerJob, "0.000"),
        ("Worker process CPU per job (ms)", x => x.ProcessCpuMsPerJob, "0.000"),
        ("Allocated per job (KB)", x => x.AllocatedKbPerJob, "0.0"),
        ("Peak managed heap, sampled (MB)", x => WarpOnly(x, x.PeakHeapMb), "0.0"),
        ("Managed heap after a full GC at the end (MB)", x => WarpOnly(x, x.HeapAfterGcMb), "0.0"),
        ("Peak process memory, sampled (MB, noisy)", x => WarpOnly(x, x.PeakProcessMemoryMb), "0"),
        ("Process memory after a full GC at the end (MB, noisy)", x => WarpOnly(x, x.ProcessMemoryAfterGcMb), "0"),
        ("Gen 0 collections per 1,000 jobs", x => WarpOnly(x, x.Gen0Collections * 1000.0 / x.Jobs), "0.0"),
        ("Gen 2 collections per 1,000 jobs", x => WarpOnly(x, x.Gen2Collections * 1000.0 / x.Jobs), "0.00"),
        ("Peak connections", x => x.PeakConnections, "0"),
        ("Idle connections (average)", x => x.AverageIdleConnections, "0.0"),
        ("Claim statements per job", x => x.ClaimStatementsPerJob, "0.00"),
        ("Jobs per claim (mean of non-empty claims)", x => x.MeanJobsPerClaim, "0.00"),
        ("Claims of 1 job", x => x.ClaimsOfOneShare, "0%"),
        ("Claims of 2–3 jobs", x => x.ClaimsOfTwoToThreeShare, "0%"),
        ("Claims of 4+ jobs", x => x.ClaimsOfFourOrMoreShare, "0%"),
        ("Empty claims per job", x => x.EmptyClaimsPerJob, "0.00"),
        ("Ideal drain, sum of delays / workers (s)", x => x.IdealDrainSeconds, "0.0"),
        ("Idle worker slots (average)", x => x.AverageIdleWorkerSlots, "0.0"),
    ];

    private static readonly string[] EngineOrder = ["warp-dispatcher", "warp-dispatcher-prefetch", "warp-single-worker", "hangfire"];

    public static string Render(List<RunResult> results)
    {
        var text = new StringBuilder();
        var first = results.FirstOrDefault();
        if (first is null)
        {
            return "No results.";
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"## Warp vs Hangfire · {first.Servers} server × {first.Workers} workers · PostgreSQL {first.PostgresVersion}");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Warp `{first.Commit}`, Hangfire {first.HangfireVersion} with Hangfire.PostgreSql. Each cell is the median of the runs, with the lowest and highest in brackets.");
        text.AppendLine();
        var memory = results.Where(x => x.MemorySampleMs is not null).ToList();
        if (memory.Count > 0)
        {
            var sample = memory[0];
            text.AppendLine(CultureInfo.InvariantCulture, $"Memory: allocation and heap are the whole process running the servers (harness included). Peaks are sampled every {sample.MemorySampleMs} ms on a thread of their own, so a shorter peak can be missed; process memory is `{sample.ProcessMemoryKind}` and varies from run to run. GC: {sample.Gc}; {sample.Runtime}. Memory rows are shown for Warp only.");
            text.AppendLine();
        }

        foreach (var job in results.GroupBy(x => x.Job).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var engines = job
                .GroupBy(x => x.Engine)
                .OrderBy(x => Array.IndexOf(EngineOrder, x.Key) is var i && i < 0 ? int.MaxValue : i)
                .ToList();
            var jobs = job.First().Jobs;
            text.AppendLine(CultureInfo.InvariantCulture, $"### {job.Key switch { "work" => "Jobs that read and update a row", "jitter" => "Jobs that wait 10 to 300 ms", "mixed" => "Mixed: half read and update a row, four in ten empty, one in ten waits 1 to 30 ms", _ => "Empty jobs" }} · {jobs:N0} jobs");
            text.AppendLine();
            text.AppendLine("| | " + string.Join(" | ", engines.Select(x => $"{Label(x.Key)} ({x.Count()} runs)")) + " |");
            text.AppendLine("|---|" + string.Concat(engines.Select(_ => "---:|")));
            foreach (var (label, value, format) in Rows)
            {
                // A row no engine measured for this job kind (the claim and jitter rows) is left out.
                if (engines.All(x => x.All(y => value(y) is null)))
                {
                    continue;
                }

                text.AppendLine($"| {label} | " + string.Join(" | ", engines.Select(x => Cell([.. x.Select(value).OfType<double>()], format))) + " |");
            }

            text.AppendLine();
        }

        return text.ToString();
    }

    // The memory rows describe Warp's own footprint; the comparison publishes no other library's memory beyond allocation.
    private static double? WarpOnly(RunResult result, double? value) =>
        result.Engine.StartsWith("warp", StringComparison.Ordinal) ? value : null;

    private static string Label(string engine) => engine switch
    {
        "warp-dispatcher" => "Warp (dispatcher, the default)",
        "warp-single-worker" => "Warp (single-worker)",
        "warp-dispatcher-prefetch" => "Warp (dispatcher, PrefetchCount = WorkerCount)",
        "hangfire" => "Hangfire",
        _ => engine,
    };

    private static string Cell(List<double> values, string format)
    {
        if (values.Count == 0)
        {
            return "—";
        }

        List<double> sorted = [.. values.Order()];
        var median = sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2;
        var text = median.ToString(format, CultureInfo.InvariantCulture);

        return sorted.Count > 1
            ? string.Create(CultureInfo.InvariantCulture, $"{text} ({sorted[0].ToString(format, CultureInfo.InvariantCulture)}–{sorted[^1].ToString(format, CultureInfo.InvariantCulture)})")
            : text;
    }
}
