using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Helper;
using Warp.Core.Logging;
using Warp.Core.Services;

namespace Warp.Core;

// Stages a job or message row on a context: the publish pipeline (policy stamps such as a Total timeout's deadline,
// NoRestart), the row itself, its trace (execution context > parent > Activity.Current > a new root) and its "Created"
// log. Shared by Publisher (on TContext) and the bridge listener (on the server context, §2.14); the caller saves.
internal sealed class JobStaging
{
    private readonly DbContext _context;
    private readonly WarpConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly IServiceProvider _serviceProvider;
    private readonly Action _onStaged;
    private readonly bool _emitEnqueueTelemetry;
    private readonly CreatedLogMessage _createdLogMessage = new();

    // emitEnqueueTelemetry: the enqueued meter and the producer span at stage time, as Publisher always has. The bridge
    // listener turns it off, because it may stage a message more than once before one commit, and records the meter
    // after its commit instead (§8.25).
    public JobStaging(DbContext context, WarpConfiguration configuration, TimeProvider timeProvider, IServiceProvider serviceProvider, Action onStaged, bool emitEnqueueTelemetry = true)
    {
        _emitEnqueueTelemetry = emitEnqueueTelemetry;
        _context = context;
        _configuration = configuration;
        _timeProvider = timeProvider;
        _serviceProvider = serviceProvider;
        _onStaged = onStaged;
    }

    public async Task<Guid> CreateMessage<T>(T message, string? queue = null, Dictionary<string, object>? adHocMetadata = null)
        where T : class, IMessage
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // Fall back to the configured default, not the literal "default" — WarpConfiguration.DefaultQueue
        // is documented as the queue used when a caller does not name one, and BatchPublisher already
        // honours it. Publisher ignoring it meant setting DefaultQueue moved batch children but left
        // ordinary publishes on "default", so a server polling only the configured queue never saw them.
        // DefaultQueue is non-nullable and initialised to "default", so this single coalesce is the whole
        // fallback chain — same resolution as CreateJob below.
        var resolvedQueue = queue ?? _configuration.DefaultQueue;

        var publishCtx = await RunPublishPipeline(message, adHocMetadata, CancellationToken.None);

        // Snapshot caller's trace context before opening the producer span. While the producer
        // span is open, Activity.Current is the producer; reading these afterwards would parent
        // the consumer to the one-tick producer span instead of to the actual caller.
        var callerTraceId = Activity.Current?.TraceId;
        var callerSpanId = Activity.Current?.SpanId;

        using var producerSpan = _emitEnqueueTelemetry ? WarpTelemetry.StartProducerActivity(resolvedQueue, WarpTelemetryAttributes.OperationSend) : null;

        // ITimeoutMessage auto-schedules itself: a delay > 0 parks the row in Scheduled until
        // ScheduledJobActivation flips it to Enqueued. Delay <= 0 falls through to immediate
        // delivery (mirrors Schedule semantics elsewhere — past scheduleTime → Enqueued).
        var (scheduleTime, state) = ResolveDelivery(message, now);

        var msg = new Job
        {
            Kind = JobKind.Message,
            Type = message.GetType().AssemblyQualifiedName!,
            Message = JsonSerializer.Serialize(message),
            Queue = resolvedQueue,
            CreateTime = now,
            ScheduleTime = scheduleTime,
            CurrentState = state,
            JobCount = 0,
            Metadata = SerializeMetadata(publishCtx.Metadata),
            Application = _configuration.ApplicationName,
        };

        // Trace propagation: inherit from execution context if inside a handler
        var executionContext = JobExecutionContext.Current;
        if (executionContext != null)
        {
            msg.TraceId = executionContext.TraceId;
            msg.SpawnedByJobId = executionContext.JobId;
        }
        else if (callerTraceId is { } msgActivityTrace)
        {
            msg.TraceId = new Guid(msgActivityTrace.ToHexString());
        }
        else
        {
            msg.TraceId = msg.Id;
        }

        if (callerSpanId is { } msgSpanId && msgSpanId != default)
        {
            msg.ParentSpanId = msgSpanId.ToHexString();
        }

        if (producerSpan != null)
        {
            producerSpan.SetTag(WarpTelemetryAttributes.MessagingMessageId, msg.Id.ToString());
            producerSpan.SetTag(WarpTelemetryAttributes.MessagingConversationId, msg.TraceId.ToString());
            producerSpan.SetTag(WarpTelemetryAttributes.WarpJobKind, JobKind.Message.ToString());
            producerSpan.SetTag(WarpTelemetryAttributes.WarpJobType, WarpTelemetry.GetShortTypeName(msg.Type));
        }

        if (_emitEnqueueTelemetry)
        {
            WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", msg.Queue), new KeyValuePair<string, object?>("kind", "message"));
        }

        await _context.Set<Job>().AddAsync(msg);
        _onStaged();

        return msg.Id;
    }

    // --- IJob: create Job rows directly ---
    public async Task<Guid> CreateJob<T>(
        T job,
        DateTime? scheduleTime,
        string? queue,
        Guid? parentId,
        Dictionary<string, object>? adHocMetadata = null)
        where T : class, IJob
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        var publishCtx = await RunPublishPipeline(job, adHocMetadata, CancellationToken.None);

        var newJob = JobHelper.CreateJob(
            job,
            scheduleTime,
            queue ?? _configuration.DefaultQueue,
            parentId,
            null,
            now,
            metadata: SerializeMetadata(publishCtx.Metadata),
            application: _configuration.ApplicationName);

        // Snapshot caller's trace context before opening the producer span. The consumer's
        // ParentSpanId must be the caller's span, not the one-tick producer span we open below.
        var callerTraceId = Activity.Current?.TraceId;
        var callerSpanId = Activity.Current?.SpanId;

        using var producerSpan = _emitEnqueueTelemetry ? WarpTelemetry.StartProducerActivity(newJob.Queue, WarpTelemetryAttributes.OperationSend) : null;

        // Automatic trace propagation: execution context > parent's trace > self
        var executionContext = JobExecutionContext.Current;
        if (executionContext != null)
        {
            newJob.TraceId = executionContext.TraceId;
            newJob.SpawnedByJobId = executionContext.JobId;
        }
        else if (parentId != null)
        {
            // Inherit trace from parent — check change tracker first (parent may not be committed yet)
            var trackedParent = _context.ChangeTracker.Entries<Job>()
                .FirstOrDefault(e => e.Entity.Id == parentId);
            newJob.TraceId = trackedParent?.Entity.TraceId
                ?? await _context.Set<Job>()
                    .Where(x => x.Id == parentId)
                    .Select(x => x.TraceId)
                    .FirstOrDefaultAsync()
                ?? newJob.Id;
        }
        else if (callerTraceId is { } jobActivityTrace)
        {
            newJob.TraceId = new Guid(jobActivityTrace.ToHexString());
        }
        else
        {
            newJob.TraceId = newJob.Id; // Root of a new trace
        }

        if (callerSpanId is { } jobSpanId && jobSpanId != default)
        {
            newJob.ParentSpanId = jobSpanId.ToHexString();
        }

        if (producerSpan != null)
        {
            producerSpan.SetTag(WarpTelemetryAttributes.MessagingMessageId, newJob.Id.ToString());
            producerSpan.SetTag(WarpTelemetryAttributes.MessagingConversationId, newJob.TraceId.ToString());
            producerSpan.SetTag(WarpTelemetryAttributes.WarpJobKind, JobKind.Job.ToString());
            producerSpan.SetTag(WarpTelemetryAttributes.WarpJobType, WarpTelemetry.GetShortTypeName(newJob.Type));
            producerSpan.SetTag(WarpTelemetryAttributes.WarpJobScheduled, scheduleTime != null);
        }

        if (_emitEnqueueTelemetry)
        {
            WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", newJob.Queue), new KeyValuePair<string, object?>("kind", "job"));
        }

        await _context.Set<Job>().AddAsync(newJob);
        await _context.Set<JobLog>().AddAsync(new JobLog
        {
            JobId = newJob.Id,
            EventType = JobLogEventTypes.Created,
            Level = "Information",
            Timestamp = now,
            Message = _createdLogMessage.For(newJob.Queue),
        });
        _onStaged();

        return newJob.Id;
    }

    private async Task<PublishContext<T>> RunPublishPipeline<T>(T job, Dictionary<string, object>? seed, CancellationToken ct)
    {
        var metadata = new Dictionary<string, object>();

        // Metadata is not inherited from the parent job. User metadata is set per publish
        // (JobParameters) or via IPublishPipelineBehavior; addon policy is resolved per handler.
        // Trace correlation threads separately through the Job's TraceId / SpawnedByJobId columns.
        if (seed != null)
        {
            foreach (var kvp in seed)
            {
                metadata[kvp.Key] = kvp.Value;
            }
        }

        var context = new PublishContext<T> { Job = job, Metadata = metadata };

        var behaviors = _serviceProvider.GetServices<IPublishPipelineBehavior<T>>().ToArray();

        // Stryker disable once Block : with no behaviors the chain is a completed task and the same context is returned
        if (behaviors.Length == 0)
        {
            return context;
        }

        PublishDelegate chain = () => Task.CompletedTask;
        for (var i = behaviors.Length - 1; i >= 0; i--)
        {
            var behavior = behaviors[i];
            var next = chain;
            chain = () => behavior.PublishAsync(context, next, ct);
        }

        await chain();
        return context;
    }

    private static string? SerializeMetadata(Dictionary<string, object> metadata)
    {
        return metadata.Count > 0 ? JsonSerializer.Serialize(metadata) : null;
    }

    private static (DateTime ScheduleTime, State State) ResolveDelivery(IMessage message, DateTime now)
    {
        if (message is ITimeoutMessage timeout && timeout.Delay > TimeSpan.Zero)
        {
            return (now + timeout.Delay, State.Scheduled);
        }

        return (now, State.Enqueued);
    }
}
