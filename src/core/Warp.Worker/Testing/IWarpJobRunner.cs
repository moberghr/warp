using Warp.Core.Handlers;

namespace Warp.Worker.Testing;

/// <summary>
/// Runs one waiting job to the end of its attempt, in process, for an application's own tests: the job goes through
/// the same worker, pipeline behaviours (retry, timeout, concurrency, rate limit, circuit breaker) and finalization as
/// on a running server, and the call returns once the attempt's outcome is committed. Nothing is polled and nothing
/// runs in the background before or after the call.
/// <para>
/// Registered by <c>AddWarpServer</c> when the worker runs. Remove Warp's hosted services in the test
/// (<c>RemoveWarpHostedServices()</c>, namespace <c>Warp.Core.Testing</c>) so no worker of the application's own
/// server claims jobs at the same time. Runs on every Warp provider, SQLite included.
/// </para>
/// </summary>
public interface IWarpJobRunner
{
    /// <summary>
    /// Runs the oldest <see cref="Core.Enums.State.Enqueued"/> job of type <typeparamref name="TJob"/> waiting in a queue
    /// this server's workers drain, once, and returns how that attempt left it.
    /// </summary>
    /// <remarks>
    /// One attempt: a job that retry puts back is <see cref="Core.Enums.State.Enqueued"/> or, with a retry delay,
    /// <see cref="Core.Enums.State.Scheduled"/> afterwards. A further call runs an enqueued retry; a scheduled one is
    /// not due and is not run. Message routing, batch and continuation release, and scheduled activation are server
    /// tasks and do not run here.
    /// </remarks>
    /// <typeparam name="TJob">The job's own type, as it was published.</typeparam>
    /// <param name="cancellationToken">Cancels the wait for the job: the handler sees it as the host stopping.</param>
    /// <returns>The job's id and the state its attempt left it in.</returns>
    /// <exception cref="InvalidOperationException">
    /// No job of type <typeparamref name="TJob"/> is waiting to run. The message says which jobs of that type exist and
    /// in which states, so a failing test reads why.
    /// </exception>
    Task<JobRunOutcome> RunNextAsync<TJob>(CancellationToken cancellationToken = default)
        where TJob : class, IJob;
}
