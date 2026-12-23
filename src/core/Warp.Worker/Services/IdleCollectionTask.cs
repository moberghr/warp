using Microsoft.Extensions.Options;

namespace Warp.Worker.Services;

/// <summary>
/// Runs <see cref="IdleCollection"/> on this server (not cluster-wide: every server checks its own workers, on its own
/// <see cref="PerServerTaskLoop{TContext}"/>). Registered only with a worker and
/// <see cref="WarpServerConfiguration.CollectWhenIdleAfter"/> set. No database work: the runner opens no
/// transaction for a task that is not cluster-wide.
/// <para>
/// A run that collected returns the heap sizes as its message, and <see cref="LogOnSuccess"/> makes the loop record
/// it as a <c>ServerLog</c> row (task <c>IdleCollection</c>, status <c>Completed</c>). The checks that collect
/// nothing return null, so they record nothing: one row per idle period, never one per check.
/// </para>
/// </summary>
internal sealed class IdleCollectionTask : IServerTask
{
    private readonly IdleCollection _collection;
    private readonly WarpServerConfiguration _configuration;

    public IdleCollectionTask(IdleCollection collection, IOptions<WarpServerConfiguration> configuration)
    {
        _collection = collection;
        _configuration = configuration.Value;
    }

    public string Name => "IdleCollection";

    public bool ClusterWide => false;

    // Twice per monitor tick, so no job's monitor loop starts and ends between two checks.
    public TimeSpan? DefaultInterval =>
        _configuration.CollectWhenIdleAfter == null ? null : RunningJobMonitor.TickFor(_configuration) / 2;

    public bool RerunImmediately => false;

    public bool LogOnSuccess => true;

    public bool LocksWithTransaction => false;

    public Task<string?> ExecuteAsync(CancellationToken ct) =>
        Task.FromResult(_collection.Check()?.Describe());
}
