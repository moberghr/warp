using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Warp.FaultSuite.Effects;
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

    /// <summary>The queues the worker drains; a queue nobody publishes to keeps a process from running jobs.</summary>
    public string[]? Queues { get; init; }

    /// <summary>Runs the outbox scenario's application writer in this process.</summary>
    public OutboxPlan? Outbox { get; init; }

    public string Serialize() => JsonSerializer.Serialize(this);

    public static WorkerExtras Parse(string json) =>
        JsonSerializer.Deserialize<WorkerExtras>(json) ?? throw new InvalidOperationException("worker: --extras is not valid JSON");

    public void Apply(WarpServerConfiguration configuration)
    {
        if (SignalIntervalMs is { } signal)
        {
            configuration.ServerTaskSignalInterval = TimeSpan.FromMilliseconds(signal);
        }

        if (Queues is { } queues)
        {
            configuration.Queues = queues;
        }
    }

    public void Apply(IServiceCollection services, WorkerOptions options)
    {
        if (Outbox is { } outbox)
        {
            services.AddSingleton(outbox);
            services.AddSingleton(new OutboxJournal(options.EffectsPath));
            services.AddHostedService<OutboxWriter>();
        }
    }
}
