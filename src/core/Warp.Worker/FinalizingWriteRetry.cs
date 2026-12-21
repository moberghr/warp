using System.Data.Common;
using Warp.Core;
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

    public static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(BaseDelayMs * (1 << attempt));
}
