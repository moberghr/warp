using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Warp.Core.BackgroundServices;
using Warp.Core.Concurrency;
using Warp.Core.RateLimit;
using Warp.FaultSuite.Effects;
using Warp.FaultSuite.Jobs;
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

    /// <summary><c>RecurringJobSchedulerInterval</c>: how often the recurring scheduler looks for due definitions.</summary>
    public int? RecurringIntervalMs { get; init; }

    /// <summary>The queues the worker drains; a queue nobody publishes to keeps a process from running jobs.</summary>
    public string[]? Queues { get; init; }

    /// <summary>Runs the outbox scenario's application writer in this process.</summary>
    public OutboxPlan? Outbox { get; init; }

    /// <summary>Hosts the singleton probe service; with <see cref="AcquirePollMs"/>, how often a waiting server tries its lease.</summary>
    public bool Singleton { get; init; }

    /// <summary><c>BackgroundServiceAcquirePollInterval</c>.</summary>
    public int? AcquirePollMs { get; init; }

    /// <summary>Turns on database push (<c>UseDatabasePush</c>, shipped settings).</summary>
    public bool Push { get; init; }

    /// <summary>Turns on the concurrency (mutex, semaphore) and rate-limit addons, in their documented order.</summary>
    public bool Limits { get; init; }

    public string Serialize() => JsonSerializer.Serialize(this);

    public static WorkerExtras Parse(string json) =>
        JsonSerializer.Deserialize<WorkerExtras>(json) ?? throw new InvalidOperationException("worker: --extras is not valid JSON");

    public void Apply<TContext>(WarpServerBuilder<TContext> configuration)
        where TContext : Microsoft.EntityFrameworkCore.DbContext
    {
        if (Singleton)
        {
            configuration.AddBackgroundService<SingletonProbeService>();
        }

        if (Push)
        {
            configuration.UseDatabasePush();
        }

        if (Limits)
        {
            configuration.AddConcurrency();
            configuration.AddRateLimit();
        }

        if (AcquirePollMs is { } poll)
        {
            configuration.BackgroundServiceAcquirePollInterval = TimeSpan.FromMilliseconds(poll);
        }

        if (SignalIntervalMs is { } signal)
        {
            configuration.ServerTaskSignalInterval = TimeSpan.FromMilliseconds(signal);
        }

        if (RecurringIntervalMs is { } recurring)
        {
            configuration.RecurringJobSchedulerInterval = TimeSpan.FromMilliseconds(recurring);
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

        if (Singleton)
        {
            services.AddSingleton(new SingletonRuns(options.EffectsPath));
        }
    }
}
