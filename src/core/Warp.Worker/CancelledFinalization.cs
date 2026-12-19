using System.Runtime.InteropServices;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;

namespace Warp.Worker;

/// <summary>
/// How a job that carries a user's cancel or delete request ends (rule 8.5): the state, its expiry, the counters and
/// the final log row. Shared by the cancelled arms of <c>WarpWorkerService</c> and <c>WarpDispatcherWorker</c>, and by
/// <c>StaleJobRecovery</c> settling a request whose worker died, so the three cannot drift (rule 8.33).
/// <para>
/// Delete ends the job <c>Deleted</c>; Cancel ends it <c>Failed</c> with <see cref="OutcomeReason.Cancelled"/>
/// and never expires it (rule 8.2). Neither writes a <c>jobstat</c> sample, an error occurrence or the failed
/// execution meter: an operator stopping a job says nothing about the handler's error rate.
/// </para>
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct CancelledFinalization(State State, DateTime? ExpireAt, IReadOnlyList<string> CounterKeys, JobLog Log)
{
    public static CancelledFinalization Build(
        CancellationMode requested,
        Guid jobId,
        Guid? workerId,
        DateTime now,
        TimeSpan expiration,
        double? durationMs)
    {
        var hourSuffix = OutcomeStatKeys.HourSuffix(now);

        // Only the value Cancel writes fails the job. Anything else, a value a later version adds included,
        // ends it Deleted, as every cancellation did before the two were told apart.
        if (requested != CancellationMode.GracefulFail)
        {
            return new CancelledFinalization(
                State.Deleted,
                now.Add(expiration),
                [OutcomeStatKeys.Deleted, OutcomeStatKeys.Hourly(OutcomeStatKeys.Deleted, hourSuffix)],
                new JobLog
                {
                    JobId = jobId,
                    EventType = JobLogEventTypes.Cancelled,
                    Timestamp = now,
                    Level = "Information",
                    Message = "Job was cancelled by user",
                    DurationMs = durationMs,
                    WorkerId = workerId,
                });
        }

        var reasonKey = OutcomeStatKeys.Reason(OutcomeStatKeys.FailedToken, OutcomeReason.Cancelled);

        return new CancelledFinalization(
            State.Failed,
            null,
            [OutcomeStatKeys.Failed, OutcomeStatKeys.Hourly(OutcomeStatKeys.Failed, hourSuffix), reasonKey, OutcomeStatKeys.Hourly(reasonKey, hourSuffix)],
            new JobLog
            {
                JobId = jobId,
                EventType = JobLogEventTypes.Failed,
                Timestamp = now,
                Level = "Warning",
                Message = "Job was cancelled by user and marked failed; it is not retried",
                DurationMs = durationMs,
                WorkerId = workerId,
            });
    }
}
