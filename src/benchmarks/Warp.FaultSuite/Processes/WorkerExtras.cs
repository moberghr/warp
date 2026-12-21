using System.Text.Json;
using Warp.Worker;

namespace Warp.FaultSuite.Processes;

/// <summary>
/// Settings a scenario adds to a worker beyond the suite's own, all public Warp settings or suite services. They
/// travel as one argument (JSON), so a scenario that needs a new one changes this record, not the worker's command
/// line.
/// </summary>
public sealed record WorkerExtras
{
    /// <summary><c>ServerTaskSignalInterval</c>: how long a signal-woken server task holds after a run.</summary>
    public int? SignalIntervalMs { get; init; }

    public string Serialize() => JsonSerializer.Serialize(this);

    public static WorkerExtras Parse(string json) =>
        JsonSerializer.Deserialize<WorkerExtras>(json) ?? throw new InvalidOperationException("worker: --extras is not valid JSON");

    public void Apply(WarpServerConfiguration configuration)
    {
        if (SignalIntervalMs is { } signal)
        {
            configuration.ServerTaskSignalInterval = TimeSpan.FromMilliseconds(signal);
        }
    }
}
