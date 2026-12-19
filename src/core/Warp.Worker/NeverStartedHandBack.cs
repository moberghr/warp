using System.Runtime.InteropServices;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Logging;
using Warp.Core.Notifications;
using Warp.Core.Services;

namespace Warp.Worker;

/// <summary>
/// What a run writes when it knows its handler never started because the host stopped (#446): the job goes back to
/// <see cref="State.Enqueued"/> at once instead of waiting, <c>Processing</c>, for stale job recovery, which would
/// apply the crash policy to it and fail a <c>[NoRestart]</c> job that never ran. Shared by <c>WarpWorkerService</c>
/// and <c>WarpDispatcherWorker</c> so the two "not run" arms cannot drift (rule 8.33).
/// <para>
/// Nothing happened, so nothing is counted: no outcome statistic, no <c>jobstat</c> sample, no error occurrence, and
/// the metadata the claim read is written back as it was (the retry count included). Only the claim's own run may
/// write it (the run id guard), and a cancel or a delete requested meanwhile still wins (<see cref="IfCancelled"/>,
/// rule 8.5). The caller announces the enqueue once it is committed (rule 6.3).
/// </para>
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct NeverStartedHandBack(JobLog Log, PendingCancellation IfCancelled)
{
    public const string Message = "Handed back to the queue: the server stopped before the handler started";

    /// <summary>
    /// Hands <paramref name="job"/> back: <see cref="State.Enqueued"/>, no worker, keep-alive or run. The job's
    /// <see cref="Job.ScheduleTime"/> stays, so it keeps its place in the queue.
    /// </summary>
    public static NeverStartedHandBack Apply(Job job, Guid workerId, DateTime now, TimeSpan jobExpirationTimeout)
    {
        // A handler found by type for this attempt is not the job's routing decision: put back as every requeue
        // does (rule 8.14), kept only for a routed message's child. A type this host cannot resolve keeps it: it may
        // be a routed child of a message this host does not know, and its handler type is then the routing decision.
        if (job.HandlerType != null && IsPlainJob(job.Type))
        {
            job.HandlerType = null;
        }

        job.CurrentState = State.Enqueued;
        job.CancellationMode = CancellationMode.None;
        job.CurrentWorkerId = null;
        job.LastKeepAlive = null;
        job.RunId = null;
        job.ExpireAt = null;

        var log = new JobLog
        {
            JobId = job.Id,
            EventType = JobLogEventTypes.Enqueued,
            Timestamp = now,
            Level = "Information",
            Message = Message,
            WorkerId = workerId,
        };

        // Should a cancel or a delete be pending, the request ends the job and this "Enqueued" row goes.
        var ifCancelled = new PendingCancellation(job.ScheduleTime, job.HandlerType, RetriedTimes(job.Metadata), null, workerId, jobExpirationTimeout);

        return new NeverStartedHandBack(log, ifCancelled);
    }

    /// <summary>
    /// The wake for a job handed back, sent once its write has committed (rule 6.3: a row modified into Enqueued is
    /// announced by its writer). Published directly, not through the enqueue relay: a hand-back happens only while
    /// the host stops, and the relay stops with it (#446).
    /// </summary>
    public static Notification Announcement(Job job) =>
        new(NotificationKind.JobEnqueued, WarpQueues.OrDefault(job.Queue));

    private static bool IsPlainJob(string? type) =>
        type != null && JobTypes.Resolve(type) is { } resolved && !typeof(IMessage).IsAssignableFrom(resolved);

    // As the claim read it: the attempt may not have got as far as reading it, and PendingCancellation writes it back.
    private static long RetriedTimes(string? metadata) =>
        MetadataSerializer.Deserialize(metadata).TryGetValue(WarpTelemetryAttributes.RetryMetadataRetriedTimesKey, out var value) && value is long retried
            ? retried
            : 0;
}
