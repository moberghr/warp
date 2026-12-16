using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Warp.Core;
using Warp.Core.Services;

namespace Warp.Worker.Services;

/// <summary>
/// Writes the counters of jobs that finish after their host has stopped (#446): they reach the
/// <see cref="WarpCounterBuffer"/> once <see cref="CounterBufferFlusher{TContext}"/> has made its final flush. A
/// worker host starts it at the end of its stop, over the workers that stop gave up on; with none left running,
/// the usual case, it does nothing. A drain takes each increment once, so it never repeats what the flusher wrote.
/// </summary>
internal static class LateCounterWriter
{
    /// <summary>
    /// Opens a context now, while the service provider is alive, and writes what is buffered as each running worker
    /// ends: one whose handler never returns does not hold back the others' counters. Never throws, nor does the
    /// returned task: the jobs themselves are already committed.
    /// </summary>
    public static Task WriteAsWorkersEndAsync(IEnumerable<BackgroundService> workers, IServiceScopeFactory scopeFactory, WarpCounterBuffer buffer, ILogger logger)
    {
        var running = workers
            .Select(x => x.ExecuteTask ?? Task.CompletedTask)
            .Where(x => !x.IsCompleted)
            .ToList();

        return running.Count == 0 ? Task.CompletedTask : WriteAsync(running, scopeFactory, buffer, logger);
    }

    private static async Task WriteAsync(List<Task> running, IServiceScopeFactory scopeFactory, WarpCounterBuffer buffer, ILogger logger)
    {
        try
        {
            // Before the first await, so within the host's stop.
            using var scope = scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
            while (running.Count > 0)
            {
                running.Remove(await Task.WhenAny(running).ConfigureAwait(false));
                await FlushAsync(context, buffer, logger).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Counters of jobs that finish after the host has stopped will not be written");
        }
    }

    private static async Task FlushAsync(DbContext context, WarpCounterBuffer buffer, ILogger logger)
    {
        try
        {
            context.ChangeTracker.Clear();
            await CounterRows.WriteBufferedAsync(buffer, context, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Writing the counters of a job that finished after the host had stopped failed");
        }
    }
}
