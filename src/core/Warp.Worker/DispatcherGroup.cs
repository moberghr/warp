using Microsoft.EntityFrameworkCore;

namespace Warp.Worker;

/// <summary>
/// The execution half of one dispatcher worker group, as <see cref="DispatcherGroupFactory{TContext}"/> builds it:
/// the workers, the completion writer they share (rule 6.13) and the running-job monitor (rule 6.14). Whoever
/// claims for the group feeds the workers through the channel it was built over.
/// </summary>
internal sealed class DispatcherGroup<TContext>
    where TContext : DbContext
{
    public DispatcherGroup(CompletionFlusher<TContext> flusher, RunningJobMonitor monitor, IReadOnlyList<WarpDispatcherWorker<TContext>> workers)
    {
        Flusher = flusher;
        Monitor = monitor;
        Workers = workers;
    }

    public CompletionFlusher<TContext> Flusher { get; }

    public RunningJobMonitor Monitor { get; }

    public IReadOnlyList<WarpDispatcherWorker<TContext>> Workers { get; }

    // The completion writer first, so no worker hands it a completion before it runs.
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Flusher.Start();
        foreach (var worker in Workers)
        {
            await worker.StartAsync(cancellationToken);
        }
    }
}
