using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Logging;

namespace Warp.Worker;

/// <summary>
/// How an attempt that failed, or asked to run again, ends when its job was deleted while it ran (#490): as
/// Deleted. A delete only marks a running job's row, so the attempt cannot know; the finalizing write refuses
/// a row so marked and the job is written again from this. Holds the values the attempt's own outcome replaced.
/// Shared by both worker modes, so the two cannot drift. A completed job stays Completed and a deleted one keeps
/// its reason (rule 8.5), so neither carries one.
/// </summary>
internal sealed record PendingCancellation(
    DateTime ScheduleTime,
    string? HandlerType,
    long RetriedTimes,
    double? DurationMs,
    Guid WorkerId,
    TimeSpan JobExpirationTimeout)
{
    /// <summary>Whether a job finalized to <paramref name="state"/> is Deleted instead when it was cancelled.</summary>
    public static bool Overrides(State state) => state is not (State.Completed or State.Deleted);

    /// <summary>The log row of an attempt that will not happen now.</summary>
    public static bool IsNextAttempt(JobLog log) => log.EventType is "Scheduled" or "Enqueued";

    /// <summary>
    /// Turns the finalized <paramref name="job"/> into a deleted one and returns its "Cancelled" log row, the
    /// same the worker writes when it cancels the handler itself.
    /// </summary>
    public JobLog Apply(Job job, DateTime now)
    {
        job.CurrentState = State.Deleted;
        job.ExpireAt = now.Add(JobExpirationTimeout);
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

        return new JobLog
        {
            JobId = job.Id,
            EventType = "Cancelled",
            Timestamp = now,
            Level = "Information",
            Message = "Job was cancelled by user",
            DurationMs = DurationMs,
            WorkerId = WorkerId,
        };
    }
}
