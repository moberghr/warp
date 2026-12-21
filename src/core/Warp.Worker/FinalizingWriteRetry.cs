using System.Data.Common;
using Warp.Core.Data;

namespace Warp.Worker;

// When a job's finalizing write is tried again, in both worker modes (rule 8.33 lockstep): the dispatcher's
// completion flush and the single worker's finalizing transaction. Three retries with a short exponential backoff
// (50 / 100 / 200 ms) clear a SQL Server 1205 / PostgreSQL 40P01 storm or a dropped connection without masking a
// real defect: a failure that survives them is surfaced, and the job is left Processing for StaleJobRecovery.
internal static class FinalizingWriteRetry
{
    public const int MaxRetries = 3;

    private const int BaseDelayMs = 50;

    // A deadlock or serialization failure, or a failure the provider calls transient (a command timeout, a dropped
    // connection). A raw command surfaces it as the DbException itself; EF's SaveChanges wraps it once in a
    // DbUpdateException, and a COMMIT throws it bare.
    public static bool IsTransient(IDatabaseExceptionClassifier classifier, Exception ex) =>
        classifier.IsTransientDeadlock(ex)
        || ex is DbException { IsTransient: true }
        || ex.InnerException is DbException { IsTransient: true };

    public static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(BaseDelayMs * (1 << attempt));
}
