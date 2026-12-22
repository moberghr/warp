using System.Data.Common;
using Warp.Core;
using Warp.Core.Data;

namespace Warp.Worker;

// When a job's finalizing write is tried again, in both worker modes (rule 8.33 lockstep): the dispatcher's
// completion flush and the single worker's finalizing transaction. A transient failure is retried with a backoff from
// 50 ms, doubling up to 2 s, for as long as the write can still be the run's: until the job's lease would be taken back
// by StaleJobRecovery (RetryUntil: its last keep-alive plus half of InvisibilityTimeout, the other half being margin for
// two servers' clocks, as ConfirmOwnership uses it, rule 6.12). Three retries are always made, lease or not. Past that,
// the job is left Processing for StaleJobRecovery; a write that arrives late is refused by the run id anyway. A database
// outage of a few seconds therefore no longer drops a finished job's completion and runs the job again. While the host
// stops, retries beyond the three end StopBudget after the writer learns of the stop (the dispatcher's flusher when its
// stop begins, the single worker at its first failure after the stopping token fired). A failure that is not transient
// is not retried here.
internal static class FinalizingWriteRetry
{
    // Retries made whatever the lease says: a deadlock or a dropped connection is usually cleared by the first.
    public const int MinRetries = 3;

    private const int BaseDelayMs = 50;

    // How long a stopping host keeps retrying a finalizing write past MinRetries; the dispatcher's final flush budget too.
    public static readonly TimeSpan StopBudget = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(2);

    // A deadlock or serialization failure, a database that could not be reached (the provider's classifier, then
    // Warp's provider-agnostic rules: a socket or timeout, a connection-class SQLSTATE), or a failure the provider
    // calls transient, wherever it sits in the chain: SaveChanges wraps it in a DbUpdateException, a COMMIT throws
    // it bare, and Npgsql can put an InvalidOperationException above both.
    public static bool IsTransient(IDatabaseExceptionClassifier classifier, Exception ex)
    {
        if (classifier.IsTransientDeadlock(ex) || classifier.IsConnectionFailure(ex) || WarpStartupGate.IsUnreachableByDefault(ex))
        {
            return true;
        }

        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is DbException { IsTransient: true })
            {
                return true;
            }
        }

        return false;
    }

    // 50, 100, 200 ms ... doubling, never more than MaxDelay.
    public static TimeSpan Backoff(int attempt)
    {
        var delay = TimeSpan.FromMilliseconds(BaseDelayMs * (double)(1L << Math.Min(attempt, 16)));

        return delay < MaxDelay ? delay : MaxDelay;
    }

    // Until when a write may be retried past MinRetries: the job's last keep-alive the worker knows (its claim's, or the
    // last renewal its group's monitor made, RunningJobMonitor.IWatchedJob.LastKeepAlive) plus half of InvisibilityTimeout.
    // Without a keep-alive, only the floor applies.
    public static DateTime RetryUntil(DateTime? lastKeepAlive, TimeSpan invisibilityTimeout) =>
        lastKeepAlive is { } keepAlive ? keepAlive + (invisibilityTimeout / 2) : DateTime.MinValue;

    // Whether a write that failed transiently after `retries` retries is tried again at `now`. `stoppedAt` is when its
    // worker first saw the host stopping, if it has.
    public static bool ShouldRetry(int retries, DateTime now, DateTime retryUntil, DateTime? stoppedAt) =>
        retries < MinRetries || (now < retryUntil && (stoppedAt is not { } stopped || now < stopped + StopBudget));
}
