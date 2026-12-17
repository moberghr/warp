using Warp.Core.Enums;
using Warp.Core.Handlers;

namespace Warp.Worker;

/// <summary>
/// Whether a job whose handler never ran, because the host was gone, was nevertheless decided by its pipeline (#446).
/// Shared by <c>WarpWorkerService</c> and <c>WarpDispatcherWorker</c> so the two "not run" arms cannot drift (rule 8.33).
/// </summary>
internal static class NeverRunDecision
{
    // By who decided, not by the state: a skip, a rate limit's reserved slot or a mutex's requeue was decided before the
    // exception and stands, as on a running host. Retry is the one behaviour that decides in ANSWER to an exception, and
    // an attempt that never ran must not spend or end a retry budget. No reason (a user's own behaviour) stands too.
    public static bool Stands(JobOutcome? outcome) =>
        outcome is { Reason: not (OutcomeReason.Retry or OutcomeReason.RetryExhausted or OutcomeReason.NonRetryable) };
}
