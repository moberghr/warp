using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Logging;
using Warp.Core.Observability;
using Warp.Core.Services;
using Warp.Core.Timeout;

namespace Warp.Worker;

/// <summary>
/// What one attempt at a job does around its handler, written once for <c>WarpWorkerService</c> and
/// <c>WarpDispatcherWorker</c>: the "Processing" row, the queue-wait reading, the job's span, the handler's
/// <see cref="JobContext"/>, applying an outcome, running the handler and the attempt's telemetry.
/// <para>
/// Only code the two modes ran verbatim moved here, called from where it stood, so the job path does no more than it
/// did (rule 6.1). Finalization is NOT here: each mode composes its own write (rule 8.33, guarded by
/// <c>WorkerPathLockstepTests</c>); these are the parts that had no guard and had to be changed twice.
/// </para>
/// </summary>
internal static class JobAttempt
{
    // Written with the monitor's first flush or the finalizing write, never on its own (rule 6.12).
    public static JobLog ProcessingLog(Guid jobId, Guid workerId, DateTime now) =>
        new()
        {
            JobId = jobId,
            EventType = JobLogEventTypes.Processing,
            Timestamp = now,
            Level = "Information",
            Message = $"The job {jobId} is being processed",
            WorkerId = workerId,
        };

    // Queue-wait SLI (rule 8.26): the time the job spent eligible but unclaimed. The always-on meter is recorded here, and
    // the increments for the database sink come back for the caller to stage (none under the Otel sink).
    public static IReadOnlyList<Counter> QueueWait(Job job, DateTime now, WarpServerConfiguration configuration)
    {
        var waitMs = Math.Max(0, (now - job.ScheduleTime).TotalMilliseconds);
        WarpTelemetry.RecordQueueWait(job.Queue, waitMs, configuration.ApplicationName);

        return configuration.JobMetricsSink is RecordingSink.Database or RecordingSink.Both
            ? QueueWaitKeys.Build(job.Queue, waitMs, configuration.ApplicationName, MetricTiers.Suffix(MetricTier.Fine, now, configuration.FineResolutionMinutes))
            : [];
    }

    public static Activity? StartActivity(Job job, Guid workerId, string jobTypeName)
    {
        var activity = WarpTelemetry.StartJobActivity(job.TraceId ?? job.Id, job.ParentSpanId, job.Queue);
        activity?.SetTag(WarpTelemetryAttributes.MessagingMessageId, job.Id.ToString());
        activity?.SetTag(WarpTelemetryAttributes.MessagingConversationId, (job.TraceId ?? job.Id).ToString());
        activity?.SetTag(WarpTelemetryAttributes.WarpJobType, jobTypeName);
        activity?.SetTag(WarpTelemetryAttributes.WarpJobKind, job.Kind.ToString());
        activity?.SetTag(WarpTelemetryAttributes.WarpWorkerId, workerId.ToString());

        return activity;
    }

    // The handler scope's JobContext, filled for this job. Returned before anything else is read from it, so a caller
    // whose next step throws still holds it (its metadata is what the failure arm writes back).
    public static JobContext CreateContext(IServiceProvider handlerServices, Job job, JobProgressCollector progressCollector)
    {
        var jobContext = handlerServices.GetRequiredService<JobContext>();
        jobContext.JobId = job.Id;
        jobContext.TraceId = job.TraceId ?? job.Id;
        jobContext.Metadata = MetadataSerializer.Deserialize(job.Metadata);
        jobContext.ProgressCollector = progressCollector;

        return jobContext;
    }

    // What finalization needs from the metadata, read while it is deserialized, and the attempt tag on the span.
    public static AttemptFacts ReadAttempt(JobContext jobContext, Activity? activity)
    {
        // Deadline attainment (rule 8.30): the Total-scope deadline (rule 8.7) is stamped at publish and does not change,
        // so both finalization paths can count attainment without reading it again. A cheap key probe first, so a job
        // without a deadline pays nothing (no metadata proxy).
        DateTime? totalDeadlineUtc = null;
        if (jobContext.Metadata.ContainsKey(nameof(ITimeoutMetadata.TimeoutDeadlineUtc)))
        {
            var timeoutMeta = jobContext.GetMetadata<ITimeoutMetadata>();
            if (timeoutMeta.TimeoutScope == TimeoutScope.Total && timeoutMeta.TimeoutDeadlineUtc is { } deadlineUtc)
            {
                totalDeadlineUtc = deadlineUtc;
            }
        }

        // The retry attempt (1-based), read from the metadata dict: Warp.Worker does not depend on Warp.Core.Retry.
        // Numbers come back from MetadataSerializer.Deserialize as long.
        if (jobContext.Metadata.TryGetValue(WarpTelemetryAttributes.RetryMetadataRetriedTimesKey, out var retriedTimesObj)
            && retriedTimesObj is long retriedTimes)
        {
            activity?.SetTag(WarpTelemetryAttributes.WarpJobAttempt, retriedTimes + 1);

            return new AttemptFacts(totalDeadlineUtc, retriedTimes);
        }

        activity?.SetTag(WarpTelemetryAttributes.WarpJobAttempt, 1);

        return new AttemptFacts(totalDeadlineUtc, 0);
    }

    public static async Task ExecuteAsync(Job job, IServiceProvider provider, CancellationToken cancellationToken)
    {
        var messageType = JobTypes.Resolve(job.Type!) ?? throw new WarpException($"Unknown type {job.Type}");
        var payload = JsonSerializer.Deserialize(job.Message!, messageType) ?? throw new WarpException($"Unable to deserialize message {job.Message} to type {job.Type}");

        var jobContext = provider.GetRequiredService<JobContext>();

        if (job.HandlerType != null)
        {
            var handlerType = JobTypes.ResolveHandler(job.HandlerType) ?? throw new WarpException($"Unknown handler type {job.HandlerType}");
            jobContext.HandlerType = handlerType;
            await JobDispatcher.ExecuteHandler(payload, messageType, handlerType, provider, cancellationToken);

            return;
        }

        // The host's cache builds a handler only to learn its type the first time a job type runs; a provider without
        // a server (a worker built on its own, as tests do) learns it on every attempt, as before the cache.
        var handlerTypes = provider.GetService<JobHandlerTypes>();
        var jobHandlerType = (handlerTypes != null
            ? handlerTypes.Resolve(messageType, provider)
            : JobDispatcher.DiscoverJobHandler(messageType, provider)) ?? throw new WarpException($"No handler registered for {messageType.Name}");
        job.HandlerType = jobHandlerType.AssemblyQualifiedName;
        jobContext.HandlerType = jobHandlerType;
        await JobDispatcher.ExecuteJobHandler(payload, messageType, jobHandlerType, provider, cancellationToken);
    }

    // The state an attempt leaves the job in: the outcome a behaviour decided, or the one the attempt itself reached.
    public static void ApplyOutcome(Job job, JobOutcome? outcome, State withoutOutcome)
    {
        if (outcome == null)
        {
            job.CurrentState = withoutOutcome;

            return;
        }

        job.CurrentState = outcome.State;
        if (outcome.ClearHandlerType)
        {
            job.HandlerType = null;
        }

        if (outcome.ScheduleTime != null)
        {
            job.ScheduleTime = outcome.ScheduleTime.Value;
        }
    }

    public static void RecordSucceeded(Activity? activity, Job job, string jobTypeName, JobOutcome? outcome, double durationMs)
    {
        if (outcome != null)
        {
            // A pipeline behaviour decided the job (a mutex held, a rate limit, a skip).
            var outcomeStatus = outcome.State.ToString().ToLowerInvariant();
            activity?.SetTag(WarpTelemetryAttributes.WarpJobStatus, outcomeStatus);
            activity?.SetTag(WarpTelemetryAttributes.WarpJobDurationMs, durationMs);
            activity?.AddEvent(new ActivityEvent($"warp.job.{outcomeStatus}"));

            // A behaviour can end the job Failed without a throw (a run-again limit, a saga with no instance):
            // the span says so, as RecordFailed does for a thrown failure.
            if (outcome.State == State.Failed)
            {
                activity?.SetStatus(ActivityStatusCode.Error, outcome.LogMessage is { } reason ? WarpTelemetry.TruncateMessage(reason, 256) : null);
            }

            RecordCompleted(job, jobTypeName, outcomeStatus, durationMs);

            return;
        }

        activity?.SetTag(WarpTelemetryAttributes.WarpJobStatus, "succeeded");
        activity?.SetTag(WarpTelemetryAttributes.WarpJobDurationMs, durationMs);
        activity?.AddEvent(new ActivityEvent("warp.job.completed", tags: new ActivityTagsCollection
        {
            { "duration_ms", durationMs },
        }));
        RecordCompleted(job, jobTypeName, "succeeded", durationMs);
    }

    // A run whose job was taken back while its handler ran (#576): the job is another run's, so this attempt counts
    // nowhere, the jobs-completed meter included; only its span says how it ended.
    public static void RecordTakenOver(Activity? activity)
    {
        activity?.SetTag(WarpTelemetryAttributes.WarpJobStatus, "taken-over");
        activity?.AddEvent(new ActivityEvent("warp.job.taken_over"));
    }

    public static void RecordCancelled(Activity? activity, Job job, string jobTypeName)
    {
        activity?.SetTag(WarpTelemetryAttributes.WarpJobStatus, "cancelled");
        activity?.AddEvent(new ActivityEvent("warp.job.cancelled"));
        WarpTelemetry.JobsCompleted.Add(1, new KeyValuePair<string, object?>("queue", job.Queue), new KeyValuePair<string, object?>("type", jobTypeName), new KeyValuePair<string, object?>("status", "cancelled"));
    }

    // After the outcome has been applied to the job: its state says whether the attempt runs again.
    public static void RecordFailed(Activity? activity, Job job, string jobTypeName, Exception error, double? durationMs)
    {
        // Scheduled counts as a retry: JobOutcome.RescheduledState returns Scheduled whenever the target time is in the
        // future, and RetryOptions.Delays defaults to [15,60,300], so testing Enqueued alone labelled every DEFAULT retry
        // as "failed". Must stay in step with the Enqueued-or-Scheduled branch of both finalizations that writes
        // stats:requeued.
        var willRetry = job.CurrentState is State.Enqueued or State.Scheduled;
        var errorStatus = willRetry ? "retried" : "failed";
        activity?.SetStatus(ActivityStatusCode.Error, WarpTelemetry.TruncateMessage(error.Message, 256));
        activity?.SetTag(WarpTelemetryAttributes.WarpJobStatus, errorStatus);
        activity?.SetTag(WarpTelemetryAttributes.ErrorType, error.GetType().FullName);

        if (willRetry)
        {
            activity?.AddEvent(new ActivityEvent("warp.job.retried"));
        }
        else
        {
            activity?.AddEvent(new ActivityEvent("warp.job.failed", tags: new ActivityTagsCollection
            {
                { "exception.type", error.GetType().FullName },
                { "exception.message", error.Message },
            }));
        }

        RecordCompleted(job, jobTypeName, errorStatus, durationMs ?? 0);
    }

    // Before the handler scope is disposed: what a failed or cancelled attempt staged is discarded on purpose, so the
    // publishers' unsaved-staged-jobs warning stays quiet for it.
    public static void MarkHandlerFailed()
    {
        if (JobExecutionContext.Current is { } execution)
        {
            execution.HandlerFailed = true;
        }
    }

    private static void RecordCompleted(Job job, string jobTypeName, string status, double durationMs)
    {
        WarpTelemetry.JobDuration.Record(durationMs, new KeyValuePair<string, object?>("queue", job.Queue), new KeyValuePair<string, object?>("type", jobTypeName), new KeyValuePair<string, object?>("status", status));
        WarpTelemetry.JobsCompleted.Add(1, new KeyValuePair<string, object?>("queue", job.Queue), new KeyValuePair<string, object?>("type", jobTypeName), new KeyValuePair<string, object?>("status", status));
    }
}
