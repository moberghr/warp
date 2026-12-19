using Microsoft.Extensions.Options;

namespace Warp.Worker.Services;

/// <summary>
/// Runs <see cref="IdleCollection"/> on this server (no lock key: every server checks its own workers, on its own
/// <see cref="PerServerTaskLoop{TContext}"/>). Registered only with a worker and
/// <see cref="WarpServerConfiguration.CollectWhenIdleAfter"/> set. No database work: the runner opens no
/// transaction for a task without a lock key.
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

    public string? LockKey => null;

    // Twice per monitor tick, so no job's monitor loop starts and ends between two checks.
    public TimeSpan? DefaultInterval =>
        _configuration.CollectWhenIdleAfter == null ? null : RunningJobMonitor.TickFor(_configuration) / 2;

    public bool RerunImmediately => false;

    public bool LogOnSuccess => false;

    public bool LocksWithTransaction => false;

    public Task<string?> ExecuteAsync(CancellationToken ct) =>
        Task.FromResult(_collection.Check() ? "Collected after an idle period" : null);
}
