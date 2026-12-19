using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Logging;
using Warp.Core.Services;

namespace Warp.Worker;

/// <summary>
/// How an attempt that failed, or asked to run again, ends when a cancel or a delete was requested while its job
/// ran (#490, rule 8.5). A request only marks a running job's row, so the attempt cannot know; the finalizing
/// write refuses a row so marked and the job is written again from this, as the request asked: a delete ends it
/// Deleted, a cancel ends it Failed with the cancelled reason (<see cref="CancelledFinalization"/>, the same the
/// worker writes when it cancels the handler itself). Holds the values the attempt's own outcome replaced. Shared
/// by both worker modes, so the two cannot drift. A completed job stays Completed and a deleted one keeps its
/// reason, so neither carries one; nor, for a cancel, does a failed one (<see cref="Overrides(State, CancellationMode)"/>).
/// </summary>
internal sealed record PendingCancellation(
    DateTime ScheduleTime,
    string? HandlerType,
    long RetriedTimes,
    double? DurationMs,
    Guid WorkerId,
    TimeSpan JobExpirationTimeout)
{
    /// <summary>
    /// The final log row of a run whose handler the worker already stopped for a request, set when it is that
    /// run's completion: a delete that replaced the cancel in the meantime rewrites it (rule 8.5).
    /// </summary>
    public JobLog? Replaces { get; init; }

    /// <summary>
    /// Whether some request could change how a job finalized to <paramref name="state"/> ends: whether the attempt
    /// carries a <see cref="PendingCancellation"/>. A delete is the broadest request.
    /// </summary>
    public static bool CanBeOverridden(State state) => Overrides(state, CancellationMode.Graceful);

    /// <summary>
    /// Whether a job finalized to <paramref name="state"/> ends as <paramref name="mode"/> asks instead. A delete
    /// overrides every outcome but Completed and Deleted. A cancel overrides only one that would run the job again
    /// (a retry, a requeue): a failed attempt already ended Failed and not retried, as the cancel asks, and keeps
    /// its own reason and exception. Any mode a later version adds is taken for a delete.
    /// </summary>
    public static bool Overrides(State state, CancellationMode mode) => mode switch
    {
        CancellationMode.None => false,
        CancellationMode.GracefulFail => state is State.Enqueued or State.Scheduled,
        _ => state is not (State.Completed or State.Deleted),
    };

    /// <summary>
    /// Whether <paramref name="log"/> goes when the job is written again: the row of an attempt that will not
    /// happen now, or the final row this one <see cref="Replaces"/>.
    /// </summary>
    public bool IsReplaced(JobLog log) => log.EventType is JobLogEventTypes.Scheduled or JobLogEventTypes.Enqueued || ReferenceEquals(log, Replaces);

    /// <summary>
    /// What a job already ended as <paramref name="applied"/> asks for if the request changes again before it is
    /// written (a delete over a cancel, rule 8.5): the same values, with the final row <paramref name="applied"/>
    /// wrote replaced.
    /// </summary>
    public PendingCancellation After(CancelledFinalization applied) => this with { Replaces = applied.Log };

    /// <summary>
    /// Turns the finalized <paramref name="job"/> into one that ends as <paramref name="mode"/> asks, and returns
    /// what that writes besides the job: its counters and its final log row.
    /// </summary>
    public CancelledFinalization Apply(Job job, CancellationMode mode, DateTime now)
    {
        var cancelled = CancelledFinalization.Build(mode, job.Id, WorkerId, now, JobExpirationTimeout, DurationMs);
        job.CurrentState = cancelled.State;
        job.ExpireAt = cancelled.ExpireAt;
        job.ScheduleTime = ScheduleTime;
        job.HandlerType = HandlerType;

        // The retry behaviour has counted the next attempt already: a cancelled attempt is not a spent retry.
        // The rest of the metadata stays, the policy stamped for this attempt included (rule 8.8).
        var metadata = MetadataSerializer.Deserialize(job.Metadata);
        if (metadata.Remove(WarpTelemetryAttributes.RetryMetadataRetriedTimesKey))
        {
            if (RetriedTimes > 0)
            {
                metadata[WarpTelemetryAttributes.RetryMetadataRetriedTimesKey] = RetriedTimes;
            }

            job.Metadata = System.Text.Json.JsonSerializer.Serialize(metadata);
        }

        return cancelled;
    }
}
