using Microsoft.EntityFrameworkCore;
using Warp.Core.Bridging;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Logging;
using Warp.Core.Models;

namespace Warp.Core.Services;

public interface IJobQueryService
{
    /// <summary>
    /// Jobs in <paramref name="state"/>. <paramref name="queues"/> narrows Enqueued, Awaiting and Failed to those
    /// queues (null or empty: every queue); it is ignored for the other states.
    /// </summary>
    Task<PagedList<JobModel>> GetJobsList(BaseListRequest request, State state, string? application = null, IReadOnlyList<string>? queues = null);

    Task<PagedList<JobModel>> GetScheduledJobs(BaseListRequest request, IReadOnlyList<string>? queues = null);

    Task<PagedList<JobModel>> GetRetryingJobs(BaseListRequest request);

    Task<int> CountRetryingJobs();

    Task<PagedList<JobModel>> GetJobStatesInProcess(BaseListRequest request, IReadOnlyList<string>? queues = null);

    Task<PagedList<JobModel>> GetAwaitingJobs(BaseListRequest request, IReadOnlyList<string>? queues = null);

    Task<PagedList<JobModel>> GetSiblingJobs(Guid jobId, BaseListRequest request);

    Task<PagedList<JobModel>> GetChildJobs(Guid jobId, BaseListRequest request);

    Task<PagedList<JobModel>> GetTraceJobs(Guid jobId, BaseListRequest request);

    Task<List<TraceJobModel>> GetTraceTree(Guid traceId);

    /// <summary>
    /// The trace's earliest jobs for the dashboard's job graph, capped at <see cref="TraceGraphModel.MaxJobs"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="GetTraceTree"/> stays uncapped: callers use it to check that every job in a trace has
    /// finished. This default reads through it and trims, so an existing implementation of this interface
    /// keeps compiling; the built-in one overrides it to cap in SQL.
    /// </remarks>
    async Task<TraceGraphModel> GetTraceGraph(Guid traceId)
    {
        var jobs = await GetTraceTree(traceId);

        return new TraceGraphModel
        {
            Jobs = [.. jobs.Take(TraceGraphModel.MaxJobs)],
            IsTruncated = jobs.Count > TraceGraphModel.MaxJobs,
        };
    }

    Task<UnifiedJobDetailModel?> GetJobDetailById(Guid id);

    Task<int> CountProcessingJobs();

    Task<List<TypeCountModel>> GetFailedJobTypeCounts();

    Task<PagedList<JobModel>> GetFailedJobsByType(BaseListRequest request, string type, IReadOnlyList<string>? queues = null);

    /// <summary>
    /// How many jobs each queue holds in <paramref name="state"/>, by queue name. Only for the states whose lists offer
    /// the queue filter (Enqueued, Scheduled, Processing, Awaiting, Failed); empty for any other.
    /// </summary>
    Task<List<QueueCountModel>> GetQueueCounts(State state);

    /// <summary>
    /// Jobs of one type in every state, or in <paramref name="state"/>. <paramref name="type"/> is the stored
    /// assembly-qualified name, matched exactly, or the type's full name without its assembly
    /// (<c>Shop.Jobs.SendEmail</c>, as an issue's culprit has it), which matches every stored name that continues
    /// with a comma right after it (see <see cref="JobListFilter.Type"/>).
    /// </summary>
    Task<PagedList<JobModel>> GetJobsByType(BaseListRequest request, string type, State? state, string? application = null);

    /// <summary>
    /// Jobs of one type narrowed to a topology edge (§8.35): created in a window, run by a handler, and/or published by
    /// (<c>SpawnedByJobId</c>) or children of (<c>ParentJobId</c>) a job of a given type or handler.
    /// </summary>
    Task<PagedList<JobModel>> GetJobsByType(BaseListRequest request, JobListFilter filter);

    Task<JobExecutionMetricsModel> GetJobExecutionMetrics(string? application = null);

    Task<QueueMetricsModel> GetQueueMetrics(string? application = null);
}

internal sealed class JobQueryService<TContext> : IJobQueryService
    where TContext : DbContext
{
    /// <summary>
    /// LIKE pattern matching a job that has spent at least one retry attempt. Quoted so a user-defined
    /// metadata key that merely ENDS in the same word (<c>LastRetriedTimes</c>) cannot match, and built
    /// from the pinned constant the worker already reads the key by, so the key name stays a single
    /// contract rather than a second literal that could drift from it.
    /// </summary>
    private const string RetriedTimesPattern = "%\"" + WarpTelemetryAttributes.RetryMetadataRetriedTimesKey + "\"%";

    /// <summary>
    /// The longest finished list (Completed, Failed, Deleted, failed by type) still ordered by finish time: one job_log
    /// probe per job in the list. A longer list is ordered by create time (<c>ToFinishedPageAsync</c>).
    /// </summary>
    internal const int FinishedOrderLimit = 10_000;

    private readonly DbContext _context;
    private readonly TimeProvider _timeProvider;
    private readonly int _finishedOrderLimit;

    // The Warp context (rule 2.14): AddWarp passes IWarpContext.Context, which is not a TContext. Tests lower the
    // finished-order limit instead of seeding past it.
    internal JobQueryService(DbContext context, TimeProvider timeProvider, int finishedOrderLimit = FinishedOrderLimit)
    {
        _context = context;
        _timeProvider = timeProvider;
        _finishedOrderLimit = finishedOrderLimit;
    }

    public async Task<PagedList<JobModel>> GetJobsList(BaseListRequest request, State state, string? application = null, IReadOnlyList<string>? queues = null)
    {
        var jobs = JobsInState(state, application);

        if (IsQueueFilterState(state))
        {
            jobs = InQueues(jobs, queues);
        }

        if (IsTerminalState(state))
        {
            return await ToFinishedPageAsync(jobs, request);
        }

        return await SelectListModel(OrderByCreateTimeDescending(jobs))
            .ToPagedListAsync(request);
    }

    public async Task<PagedList<JobModel>> GetScheduledJobs(BaseListRequest request, IReadOnlyList<string>? queues = null)
    {
        var jobs = await GetScheduledJobsQuery(queues)
            .ToPagedListAsync(request);

        return jobs;
    }

    /// <summary>
    /// Jobs whose last attempt threw and which are waiting to run again.
    /// </summary>
    /// <remarks>
    /// A FILTER over Scheduled + Enqueued, not a state of its own — <c>RetryPipelineBehavior</c>
    /// reschedules into Scheduled (or Enqueued when <c>RetryDelays</c> is empty) and the same rows stay
    /// listed on those pages, so these counts deliberately do not sum with the per-state ones.
    /// </remarks>
    public async Task<PagedList<JobModel>> GetRetryingJobs(BaseListRequest request)
    {
        var rows = await GetRetryingJobsQuery()
            .ToPagedListAsync(request);

        return new PagedList<JobModel>(rows.TotalCount, [.. rows.Items.ConvertAll(ToJobModel)], rows.PageCount);
    }

    /// <summary>
    /// How many jobs are waiting on a retry, for the dashboard's sidebar badge.
    /// </summary>
    /// <remarks>
    /// A dedicated count rather than reading <c>TotalCount</c> off a one-row page:
    /// <c>ToPagedListAsync</c> issues its <c>CountAsync</c> AND the <c>Skip</c>/<c>Take</c> query, so
    /// asking the list endpoint for a badge runs this scan twice and materialises a row that is thrown
    /// away. Since the scan is the expensive part of the feature (docs/perf-results.md), the badge gets
    /// its own single-scan path.
    /// </remarks>
    public async Task<int> CountRetryingJobs()
    {
        return await RetryingJobs().CountAsync();
    }

    public async Task<int> CountProcessingJobs()
    {
        return await Jobs()
            .Where(x => x.CurrentState == State.Processing)
            .CountAsync();
    }

    public async Task<PagedList<JobModel>> GetJobStatesInProcess(BaseListRequest request, IReadOnlyList<string>? queues = null)
    {
        var processing = InQueues(Jobs().Where(x => x.CurrentState == State.Processing), queues);

        var jobs = await OrderByCreateTimeDescending(processing)
            .Select(x => new JobModel
            {
                Id = x.Id,
                CurrentState = x.CurrentState,
                CancellationMode = x.CancellationMode,
                HandlerType = x.HandlerType,
                CreateTime = x.CreateTime,
                Message = x.Message,
                ScheduleTime = x.ScheduleTime,
                Type = x.Type,
                Queue = x.Queue,
            })
            .ToPagedListAsync(request);
        return jobs;
    }

    public async Task<PagedList<JobModel>> GetAwaitingJobs(BaseListRequest request, IReadOnlyList<string>? queues = null)
    {
        return await SelectListModel(OrderByCreateTimeDescending(InQueues(JobsInState(State.Awaiting, application: null), queues)))
            .ToPagedListAsync(request);
    }

    public async Task<PagedList<JobModel>> GetSiblingJobs(Guid jobId, BaseListRequest request)
    {
        var parentJobId = await _context.Set<Job>()
            .Where(x => x.Id == jobId)
            .Select(x => x.ParentJobId)
            .FirstOrDefaultAsync();

        if (parentJobId == null)
        {
            return new PagedList<JobModel>(0, [], 0);
        }

        return await _context.Set<Job>()
            .Where(x => x.ParentJobId == parentJobId && x.Kind == JobKind.Job && x.Id != jobId)
            .OrderByDescending(x => x.CreateTime)
            .Select(x => new JobModel
            {
                Id = x.Id,
                Type = x.Type,
                Message = x.Message,
                CreateTime = x.CreateTime,
                ScheduleTime = x.ScheduleTime,
                CurrentState = x.CurrentState,
                CancellationMode = x.CancellationMode,
                HandlerType = x.HandlerType,
            })
            .ToPagedListAsync(request);
    }

    public async Task<PagedList<JobModel>> GetChildJobs(Guid jobId, BaseListRequest request)
    {
        return await _context.Set<Job>()
            .Where(x => x.ParentJobId == jobId)
            .OrderByDescending(x => x.CreateTime)
            .Select(x => new JobModel
            {
                Id = x.Id,
                Type = x.Type,
                Message = x.Message,
                CreateTime = x.CreateTime,
                ScheduleTime = x.ScheduleTime,
                CurrentState = x.CurrentState,
                CancellationMode = x.CancellationMode,
                HandlerType = x.HandlerType,
            })
            .ToPagedListAsync(request);
    }

    public async Task<PagedList<JobModel>> GetTraceJobs(Guid jobId, BaseListRequest request)
    {
        var traceId = await _context.Set<Job>()
            .Where(x => x.Id == jobId)
            .Select(x => x.TraceId)
            .FirstOrDefaultAsync();

        if (traceId == null)
        {
            return new PagedList<JobModel>(0, [], 0);
        }

        return await _context.Set<Job>()
            .Where(x => x.TraceId == traceId && x.Id != jobId)
            .OrderBy(x => x.CreateTime)
            .Select(x => new JobModel
            {
                Id = x.Id,
                Type = x.Type,
                Message = x.Message,
                CreateTime = x.CreateTime,
                ScheduleTime = x.ScheduleTime,
                CurrentState = x.CurrentState,
                CancellationMode = x.CancellationMode,
                HandlerType = x.HandlerType,
            })
            .ToPagedListAsync(request);
    }

    public async Task<List<TraceJobModel>> GetTraceTree(Guid traceId)
    {
        return await _context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.TraceId == traceId)
            .OrderBy(x => x.CreateTime)
            .Select(x => new TraceJobModel
            {
                Id = x.Id,
                Kind = x.Kind,
                Type = x.Type,
                HandlerType = x.HandlerType,
                CurrentState = x.CurrentState,
                ParentJobId = x.ParentJobId,
                SpawnedByJobId = x.SpawnedByJobId,
                CreateTime = x.CreateTime,
            })
            .ToListAsync();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads one row past the cap to learn whether the trace is truncated, served by the TraceId index.
    /// </remarks>
    public async Task<TraceGraphModel> GetTraceGraph(Guid traceId)
    {
        var jobs = await _context.Set<Job>()
            .Where(x => x.TraceId == traceId)
            .OrderBy(x => x.CreateTime)
            .ThenBy(x => x.Id)
            .Take(TraceGraphModel.MaxJobs + 1)
            .Select(x =>
                new TraceJobModel
                {
                    Id = x.Id,
                    Kind = x.Kind,
                    Type = x.Type,
                    HandlerType = x.HandlerType,
                    CurrentState = x.CurrentState,
                    ParentJobId = x.ParentJobId,
                    SpawnedByJobId = x.SpawnedByJobId,
                    CreateTime = x.CreateTime,
                })
            .ToListAsync();

        // Bridge sources/targets (#441): the graph draws the broker queue between the send and the received job.
        var bridgeFacts = await BridgeTraceFacts.ReadAsync(_context, traceId, TraceGraphModel.MaxJobs + 1, CancellationToken.None);
        foreach (var job in jobs)
        {
            BridgeTraceFacts.Apply(job, bridgeFacts);
        }

        return new TraceGraphModel
        {
            Jobs = [.. jobs.Take(TraceGraphModel.MaxJobs)],
            IsTruncated = jobs.Count > TraceGraphModel.MaxJobs,
        };
    }

    public async Task<UnifiedJobDetailModel?> GetJobDetailById(Guid id)
    {
        var job = await _context.Set<Job>()
            .Where(x => x.Id == id)
            .Select(x => new UnifiedJobDetailModel
            {
                Id = x.Id,
                Kind = x.Kind,
                Type = x.Type,
                CurrentState = x.CurrentState,
                CreateTime = x.CreateTime,
                CancellationMode = x.CancellationMode,
                Message = x.Message,
                HandlerType = x.HandlerType,
                ScheduleTime = x.ScheduleTime == DateTime.MinValue ? null : x.ScheduleTime,
                ContinuationOptions = x.ContinuationOptions,
                Queue = x.Queue,
                TraceId = x.TraceId,
                MetadataJson = x.Metadata,
            })
            .FirstOrDefaultAsync();

        if (job == null)
        {
            return null;
        }

        // Lifecycle rows only. Handler output and reported progress grow with the job (a chatty
        // handler writes tens of thousands of rows) and are read through IJobLogQueryService.
        job.Logs = await _context.Set<JobLog>()
            .Where(x => x.JobId == id)
            .Where(x => x.EventType != JobLogEventTypes.Log)
            .Where(x => x.EventType != JobLogEventTypes.Progress)
            .OrderBy(x => x.Timestamp)
            .Select(x => new JobLogModel
            {
                Id = x.Id,
                EventType = x.EventType,
                Timestamp = x.Timestamp,
                Level = x.Level,
                Message = x.Message,
                Exception = x.Exception,
                DurationMs = x.DurationMs,
                WorkerId = x.WorkerId,
            })
            .ToListAsync();

        // Origin: the inbound HTTP request that started this trace (reverse of the endpoint's
        // request→jobs drill-down — jobs enqueued during a request share its trace id). Only when
        // tracing was active (TraceId set); the earliest request row on the trace is the originator.
        if (job.TraceId is { } traceId)
        {
            var origin = await _context.Set<EndpointCallLog>()
                .AsNoTracking()
                .Where(x => x.TraceId == traceId)
                .OrderBy(x => x.Timestamp)
                .Select(x =>
                    new
                    {
                        x.Id,
                        x.Method,
                        x.RouteTemplate,
                        x.User,
                    })
                .FirstOrDefaultAsync();

            if (origin != null)
            {
                job.Origin = new JobOriginModel
                {
                    Method = origin.Method,
                    RouteTemplate = origin.RouteTemplate,
                    User = origin.User,
                    CallId = origin.Id,
                    EndpointId = UrlSafeId.Encode($"{origin.Method} {origin.RouteTemplate}"),
                };
            }
        }

        // Bridge facts (#441): metadata only. The sender's job is linked when it is in this database (by primary key).
        if (job.MetadataJson is not null)
        {
            var metadata = MetadataSerializer.Deserialize(job.MetadataJson);
            job.BridgeTarget = BridgeJobFacts.ReadTarget(metadata);
            job.BridgeSource = BridgeJobFacts.ReadSource(metadata, job.CreateTime);
            if (job.BridgeSource?.SenderJobId is { } senderJobId)
            {
                job.BridgeSource.SenderJob = await _context.Set<Job>()
                    .AsNoTracking()
                    .Where(x => x.Id == senderJobId)
                    .Select(x => new ContinuationInfo
                    {
                        Id = x.Id,
                        Kind = x.Kind,
                        CurrentState = x.CurrentState,
                        Type = x.Type,
                        HandlerType = x.HandlerType,
                    })
                    .FirstOrDefaultAsync();
            }
        }

        // Parent job details
        var parentJobId = await _context.Set<Job>()
            .Where(x => x.Id == id)
            .Select(x => x.ParentJobId)
            .FirstOrDefaultAsync();

        if (parentJobId != null)
        {
            job.ParentJob = await _context.Set<Job>()
                .Where(x => x.Id == parentJobId)
                .Select(x => new ContinuationInfo
                {
                    Id = x.Id,
                    Kind = x.Kind,
                    CurrentState = x.CurrentState,
                    Type = x.Type,
                    HandlerType = x.HandlerType,
                })
                .FirstOrDefaultAsync();
        }

        // Spawned-by job details
        var spawnedByJobId = await _context.Set<Job>()
            .Where(x => x.Id == id)
            .Select(x => x.SpawnedByJobId)
            .FirstOrDefaultAsync();

        if (spawnedByJobId != null)
        {
            job.SpawnedByJob = await _context.Set<Job>()
                .Where(x => x.Id == spawnedByJobId)
                .Select(x => new ContinuationInfo
                {
                    Id = x.Id,
                    Kind = x.Kind,
                    CurrentState = x.CurrentState,
                    Type = x.Type,
                    HandlerType = x.HandlerType,
                })
                .FirstOrDefaultAsync();
        }

        // Continuations (children linked via ParentJobId)
        // For batches/messages, exclude their own Job children (shown in FilteredJobsTable)
        var continuationsQuery = _context.Set<Job>()
            .Where(x => x.ParentJobId == id);

        if (job.Kind == JobKind.Batch || job.Kind == JobKind.Message)
        {
            continuationsQuery = continuationsQuery.Where(x => x.Kind != JobKind.Job);
        }

        // Both lists are capped: a fan-out handler can spawn tens of thousands of jobs, and the
        // detail is refetched while the dashboard is open. The counts say how many exist.
        job.ContinuationCount = await continuationsQuery.CountAsync();
        job.Continuations = await continuationsQuery
            .OrderBy(x => x.CreateTime)
            .Take(UnifiedJobDetailModel.MaxRelatedJobs)
            .Select(x => new ContinuationInfo
            {
                Id = x.Id,
                Kind = x.Kind,
                CurrentState = x.CurrentState,
                Type = x.Type,
                HandlerType = x.HandlerType,
            })
            .ToListAsync();

        // Spawned jobs (created by this job's handler). Nothing indexes SpawnedByJobId, so the read is narrowed to
        // this job's trace first (the TraceId index): a job published from a handler takes SpawnedByJobId and
        // TraceId from the same JobExecutionInfo (JobStaging, BatchPublisher), whose TraceId both workers set to
        // the running job's TraceId ?? Id. No other code writes SpawnedByJobId, and no code changes a TraceId.
        var spawnTraceId = job.TraceId ?? job.Id;
        var spawnedQuery = _context.Set<Job>()
            .Where(x => x.TraceId == spawnTraceId)
            .Where(x => x.SpawnedByJobId == id);
        job.SpawnedJobCount = await spawnedQuery.CountAsync();
        job.SpawnedJobs = await spawnedQuery
            .OrderBy(x => x.CreateTime)
            .Take(UnifiedJobDetailModel.MaxRelatedJobs)
            .Select(x => new ContinuationInfo
            {
                Id = x.Id,
                Kind = x.Kind,
                CurrentState = x.CurrentState,
                Type = x.Type,
                HandlerType = x.HandlerType,
            })
            .ToListAsync();

        // Batch: compute completed/failed/deleted from children
        if (job.Kind == JobKind.Batch)
        {
            var childCounts = await _context.Set<Job>()
                .Where(x => x.ParentJobId == id && x.Kind == JobKind.Job)
                .GroupBy(x => x.CurrentState)
                .Select(g => new { State = g.Key, Count = g.Count() })
                .ToListAsync();

            job.TotalJobs = childCounts.Sum(c => c.Count);
            job.CompletedJobs = childCounts.Where(c => c.State == State.Completed).Sum(c => c.Count);
            job.FailedJobs = childCounts.Where(c => c.State == State.Failed).Sum(c => c.Count);
            job.DeletedJobs = childCounts.Where(c => c.State == State.Deleted).Sum(c => c.Count);
        }

        return job;
    }

    public async Task<List<TypeCountModel>> GetFailedJobTypeCounts()
    {
        return await Jobs()
            .Where(x => x.CurrentState == State.Failed)
            .GroupBy(x => x.Type)
            .Select(g => new TypeCountModel { Type = g.Key!, Count = g.Count() })
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Type)
            .ToListAsync();
    }

    public async Task<PagedList<JobModel>> GetFailedJobsByType(BaseListRequest request, string type, IReadOnlyList<string>? queues = null)
    {
        var failed = Jobs()
            .Where(x => x.CurrentState == State.Failed)
            .Where(x => x.Type == type);

        return await ToFinishedPageAsync(InQueues(failed, queues), request);
    }

    public async Task<List<QueueCountModel>> GetQueueCounts(State state)
    {
        if (!IsQueueFilterState(state))
        {
            return [];
        }

        var counts = await JobsInState(state, application: null)
            .GroupBy(x => x.Queue)
            .Select(x =>
                new QueueCountModel
                {
                    Queue = x.Key,
                    Count = x.Count(),
                })
            .ToListAsync();

        // Ordered here, not in SQL: the database's collation would sort differently per provider.
        return [.. counts.OrderBy(x => x.Queue, StringComparer.Ordinal)];
    }

    // #1: all jobs of a given type across states (newest-first by create time), with an optional state
    // filter. Backs the clickable job type in the dashboard. Ordered by create time (not finished time)
    // because the result mixes terminal and in-flight jobs.
    public Task<PagedList<JobModel>> GetJobsByType(BaseListRequest request, string type, State? state, string? application = null)
        => GetJobsByType(request, new JobListFilter { Type = type, State = state, Application = application });

    public async Task<PagedList<JobModel>> GetJobsByType(BaseListRequest request, JobListFilter filter)
    {
        var jobs = JobsOfType(filter);

        if (filter.State is { } s)
        {
            jobs = jobs.InState(s);
        }

        if (!string.IsNullOrEmpty(filter.Application))
        {
            jobs = jobs.Where(x => x.Application == filter.Application);
        }

        if (filter.From is { } from)
        {
            jobs = jobs.Where(x => x.CreateTime >= from);
        }

        if (filter.To is { } to)
        {
            jobs = jobs.Where(x => x.CreateTime < to);
        }

        if (!string.IsNullOrEmpty(filter.Handler))
        {
            var handler = TypeMatch.For(filter.Handler, filter.AnyVersion);
            jobs = handler.Pattern is { } pattern
                ? jobs.Where(x => EF.Functions.Like(x.HandlerType!, pattern, TypeMatch.Escape))
                : jobs.Where(x => x.HandlerType == filter.Handler);
        }

        // The parent is matched by primary key from the child (Where, not a projection: §5.2 is about Select).
        var parents = _context.Set<Job>();
        if (!string.IsNullOrEmpty(filter.SpawnedByType))
        {
            var spawnedBy = TypeMatch.For(filter.SpawnedByType, filter.AnyVersion);
            jobs = spawnedBy.Pattern is { } pattern
                ? jobs.Where(x => parents.Where(y => y.Id == x.SpawnedByJobId).Where(y => EF.Functions.Like(y.Type!, pattern, TypeMatch.Escape)).Any())
                : jobs.Where(x => parents.Where(y => y.Id == x.SpawnedByJobId).Where(y => y.Type == filter.SpawnedByType).Any());
        }

        if (!string.IsNullOrEmpty(filter.SpawnedByHandler))
        {
            var spawnedBy = TypeMatch.For(filter.SpawnedByHandler, filter.AnyVersion);
            jobs = spawnedBy.Pattern is { } pattern
                ? jobs.Where(x => parents.Where(y => y.Id == x.SpawnedByJobId).Where(y => EF.Functions.Like(y.HandlerType!, pattern, TypeMatch.Escape)).Any())
                : jobs.Where(x => parents.Where(y => y.Id == x.SpawnedByJobId).Where(y => y.HandlerType == filter.SpawnedByHandler).Any());
        }

        if (!string.IsNullOrEmpty(filter.ParentType))
        {
            var parent = TypeMatch.For(filter.ParentType, filter.AnyVersion);
            jobs = parent.Pattern is { } pattern
                ? jobs.Where(x => parents.Where(y => y.Id == x.ParentJobId).Where(y => EF.Functions.Like(y.Type!, pattern, TypeMatch.Escape)).Any())
                : jobs.Where(x => parents.Where(y => y.Id == x.ParentJobId).Where(y => y.Type == filter.ParentType).Any());
        }

        if (!string.IsNullOrEmpty(filter.ParentHandler))
        {
            var parent = TypeMatch.For(filter.ParentHandler, filter.AnyVersion);
            jobs = parent.Pattern is { } pattern
                ? jobs.Where(x => parents.Where(y => y.Id == x.ParentJobId).Where(y => EF.Functions.Like(y.HandlerType!, pattern, TypeMatch.Escape)).Any())
                : jobs.Where(x => parents.Where(y => y.Id == x.ParentJobId).Where(y => y.HandlerType == filter.ParentHandler).Any());
        }

        if (filter.ParentKind is { } parentKind)
        {
            jobs = jobs.Where(x => parents.Where(y => y.Id == x.ParentJobId).Where(y => y.Kind == parentKind).Any());
        }

        // An unnamed batch stores no Type: its children are matched by a parent with none.
        if (filter.ParentUnnamed)
        {
            jobs = jobs.Where(x => parents.Where(y => y.Id == x.ParentJobId).Where(y => y.Type == null).Any());
        }

        return await OrderByCreateTimeDescending(jobs)
            .Select(x =>
                new JobModel
                {
                    Id = x.Id,
                    Type = x.Type,
                    Message = x.Message,
                    CreateTime = x.CreateTime,
                    ScheduleTime = x.ScheduleTime,
                    CurrentState = x.CurrentState,
                    CancellationMode = x.CancellationMode,
                    HandlerType = x.HandlerType,
                })
            .ToPagedListAsync(request);
    }

    /// <summary>
    /// Base query that returns only actual jobs (excludes messages and batches).
    /// </summary>
    private IQueryable<Job> Jobs()
    {
        return _context.Set<Job>().Where(j => j.Kind == JobKind.Job);
    }

    // The by-type list's type predicate. A name without an assembly part (an issue's culprit, #478) matches the
    // stored assembly-qualified names of that type, and the exact name beside them; a name that carries its
    // assembly is matched exactly, or in any version with AnyVersion (TypeMatch).
    private IQueryable<Job> JobsOfType(JobListFilter filter)
    {
        if (TypeMatch.ShortNamePattern(filter.Type) is { } shortNamePattern)
        {
            return Jobs().Where(x => x.Type == filter.Type || EF.Functions.Like(x.Type!, shortNamePattern, TypeMatch.Escape));
        }

        return TypeMatch.For(filter.Type, filter.AnyVersion).Pattern is { } typePattern
            ? Jobs().Where(x => EF.Functions.Like(x.Type!, typePattern, TypeMatch.Escape))
            : Jobs().Where(x => x.Type == filter.Type);
    }

    // Orders jobs by latest terminal-event timestamp descending (the create time when a job has none), then by id so
    // equal times page stably. Translates to ORDER BY COALESCE((SELECT MAX(timestamp) FROM job_log WHERE job_id = j.id
    // AND event_type IN (...)), create_time) DESC: a probe of the composite (job_id, event_type, timestamp) index on
    // job_log PER ROW of the list, so it is only applied to a list of at most FinishedOrderLimit jobs
    // (ToFinishedPageAsync). Only meaningful for terminal-state listings (see IsTerminalState) where a terminal log row
    // is expected to exist.
    //
    // SQL Server expands the COALESCE to a CASE that names the subquery twice (two probes per row). A form with the
    // fallback inside one subquery (TOP 1 over a LEFT JOIN) was tried and measured on a 1.1M-job lab: SQL Server
    // 1.0-1.9x, PostgreSQL 0.67-1.10x (no gain, slightly slower), so this, the simpler form, stays.
    private IOrderedQueryable<Job> OrderByFinishedTimeDescending(IQueryable<Job> jobs)
    {
        return jobs
            .OrderByDescending(x =>
                _context.Set<JobLog>()
                    .Where(l => l.JobId == x.Id)
                    .Where(l => TerminalEvents.EventTypes.Contains(l.EventType))
                    .Max(l => (DateTime?)l.Timestamp) ?? x.CreateTime)
            .ThenByDescending(x => x.Id);
    }

    // One page of a finished list (Completed, Failed, Deleted, failed by type).
    //
    // Ordering by finish time sorts the WHOLE list (a job_log probe per job), so it is done only while the list holds
    // at most FinishedOrderLimit jobs: then the order is exact, latest finish first. A longer list is ordered by
    // create time, newest first, read off the listing index (Kind, CurrentState, CreateTime) with no job_log probe.
    // Both orders end in Id, so paging never repeats or skips a row while the list does not change. A list's order
    // switches when it grows past the limit. A page at or past the end returns empty after the count, with no
    // ordering query.
    private async Task<PagedList<JobModel>> ToFinishedPageAsync(IQueryable<Job> jobs, BaseListRequest request)
    {
        var totalCount = await jobs.CountAsync();
        var pageCount = (int)Math.Ceiling(totalCount / (double)request.PageSize);
        var skip = PagedListExtensions.SkipFor(request.Page, request.PageSize);
        if (skip >= totalCount)
        {
            return new PagedList<JobModel>(totalCount, [], pageCount);
        }

        var ordered = totalCount <= _finishedOrderLimit
            ? OrderByFinishedTimeDescending(jobs)
            : OrderByCreateTimeDescending(jobs).ThenByDescending(x => x.Id);

        var items = await SelectListModel(ordered)
            .Skip(skip)
            .Take(request.PageSize)
            .ToListAsync();

        return new PagedList<JobModel>(totalCount, items, pageCount);
    }

    // Non-terminal-state pages (Enqueued/Processing/Scheduled/Awaiting) never have a
    // terminal log row, so OrderByFinishedTimeDescending would issue a correlated subquery
    // for every row only to fall through to CreateTime. Use a plain CreateTime sort here —
    // same result, no subquery cost.
    private static IOrderedQueryable<Job> OrderByCreateTimeDescending(IQueryable<Job> jobs)
        => jobs.OrderByDescending(x => x.CreateTime);

    // Paired with TerminalEventTypes — both lists must be updated together when a new
    // terminal State is introduced. The compiler-checked `nameof()` references above and
    // the enum constants here keep that pairing grep-able.
    private static bool IsTerminalState(State state)
        => state is State.Completed or State.Failed or State.Deleted;

    /// <summary>
    /// The retrying-jobs filter, shared by the listing and the badge count so the two cannot diverge.
    /// </summary>
    private IQueryable<Job> RetryingJobs()
    {
        return Jobs()
            .Where(x => x.CurrentState == State.Scheduled || x.CurrentState == State.Enqueued)
            .Where(x => x.Metadata != null)
            .Where(x => EF.Functions.Like(x.Metadata!, RetriedTimesPattern));
    }

    /// <summary>
    /// The retrying-jobs query: live rows carrying a spent-attempt count, newest first.
    /// </summary>
    /// <remarks>
    /// The PRESENCE of the <c>RetriedTimes</c> key is the exact test and no value comparison is needed:
    /// <c>PolicyResolver.StampRetry</c> writes only <c>MaxRetries</c>/<c>RetryDelays</c>, the generated
    /// metadata getter is a pure read (<c>TryGetValue ... : default!</c>, so reading never inserts), and
    /// the single writer is <c>RetryPipelineBehavior</c>'s <c>meta.RetriedTimes = retriedTimes + 1</c> —
    /// always >= 1. There is therefore no <c>"RetriedTimes":0</c> row to exclude.
    /// <para>
    /// Metadata is an open <c>Dictionary&lt;string, object&gt;</c> serialized into a text column, so this
    /// is a substring match no index covers: ~24 ms warm / 160 ms cold against an 86k live backlog, and
    /// the cost is set by the backlog size, NOT by how many jobs are actually retrying (the scan examines
    /// every backlog row and discards non-matches). That is affordable only because the query is
    /// triggered by navigation. Never wire this count into <c>DashboardStatsService.GetWarpStatus</c>,
    /// and keep its client-side query key out of the <c>['jobs']</c> invalidation scope — either puts the
    /// scan on a repeating trigger. See <c>docs/perf-results.md</c> (2026-09-10) for the numbers, the
    /// rejected jsonb variant, and the partial-index escape hatch.
    /// </para>
    /// <para>
    /// <c>EF.Functions.Like</c> rather than <c>string.Contains</c> so the emitted operator is LIKE on both
    /// providers (Contains can translate to <c>strpos</c> on Npgsql), which is what that partial index
    /// matches.
    /// </para>
    /// </remarks>
    private IQueryable<RetryingJobRow> GetRetryingJobsQuery()
    {
        return OrderByCreateTimeDescending(RetryingJobs())
            .Select(x =>
                new RetryingJobRow
                {
                    Id = x.Id,
                    CurrentState = x.CurrentState,
                    CancellationMode = x.CancellationMode,
                    HandlerType = x.HandlerType,
                    CreateTime = x.CreateTime,
                    Message = x.Message,
                    ScheduleTime = x.ScheduleTime,
                    Type = x.Type,
                    Metadata = x.Metadata,
                });
    }

    /// <summary>
    /// Maps a paged row to the dashboard model, parsing the attempt count out of the metadata blob.
    /// </summary>
    /// <remarks>
    /// Metadata is read here and never projected onto <see cref="JobModel"/> — it carries mutex and
    /// rate-limit keys that must not reach the dashboard (§1.2). The raw dictionary entry is read through
    /// the pinned key constant rather than <c>IRetryMetadata</c>, mirroring the worker, so the read path
    /// takes no dependency on the Retry addon. Numbers come back from <c>MetadataSerializer</c> as long.
    /// </remarks>
    private static JobModel ToJobModel(RetryingJobRow row)
    {
        var metadata = MetadataSerializer.Deserialize(row.Metadata);
        int? retryCount = metadata.TryGetValue(WarpTelemetryAttributes.RetryMetadataRetriedTimesKey, out var value)
            && value is long retriedTimes
                ? (int)retriedTimes
                : null;

        return new JobModel
        {
            Id = row.Id,
            CurrentState = row.CurrentState,
            CancellationMode = row.CancellationMode,
            HandlerType = row.HandlerType,
            CreateTime = row.CreateTime,
            Message = row.Message,
            ScheduleTime = row.ScheduleTime,
            Type = row.Type,
            RetryCount = retryCount,
        };
    }

    private IQueryable<JobModel> GetScheduledJobsQuery(IReadOnlyList<string>? queues)
    {
        var jobs = InQueues(Jobs().Where(x => x.CurrentState == State.Scheduled), queues);

        return OrderByCreateTimeDescending(jobs)
            .Select(x =>
                new JobModel
                {
                    Id = x.Id,
                    CurrentState = x.CurrentState,
                    CancellationMode = x.CancellationMode,
                    HandlerType = x.HandlerType,
                    CreateTime = x.CreateTime,
                    Message = x.Message,
                    ScheduleTime = x.ScheduleTime,
                    Type = x.Type,
                    Queue = x.Queue,
                });
    }

    // Per-job-TYPE + per-HANDLER execution metrics (§8.19 multi-app observability), read from the durable
    // Statistic aggregates (plus not-yet-collapsed Counter rows so a just-folded value is not missing) folded
    // from the jobstat: / jobstat-app: counter family (§ JobStatsKeys). Read-only §5.3 (AsNoTracking + Select).
    // Because the metrics live in Statistic — not Job — they remain readable AFTER the underlying Job rows are
    // cleaned up (the whole point). A null application reads the app-agnostic totals + latency histogram
    // (percentiles populated); a supplied application reads the disjoint per-app slice (count/duration/error
    // rate; percentiles 0 — the app family carries no histogram, to bound counter volume).
    public async Task<JobExecutionMetricsModel> GetJobExecutionMetrics(string? application = null)
    {
        var byType = new Dictionary<string, ExecutionAccumulator>(StringComparer.Ordinal);
        var byHandler = new Dictionary<string, ExecutionAccumulator>(StringComparer.Ordinal);

        ExecutionAccumulator Bucket(string dimension, string id)
        {
            var map = string.Equals(dimension, JobStatsKeys.HandlerMarker, StringComparison.Ordinal) ? byHandler : byType;
            if (!map.TryGetValue(id, out var acc))
            {
                acc = new ExecutionAccumulator();
                map[id] = acc;
            }

            return acc;
        }

        if (application is null)
        {
            const string prefix = JobStatsKeys.Prefix + ":";
            foreach (var row in await LoadMergedStatsAsync(prefix))
            {
                if (JobStatsKeys.TryParsePct(row.Key, out var pctDim, out var pctId, out var upperMs))
                {
                    Bucket(pctDim, pctId).AddBucket(upperMs, row.Value);

                    continue;
                }

                if (JobStatsKeys.TryParseTotal(row.Key, out var dim, out var id, out var token))
                {
                    Bucket(dim, id).Add(token, row.Value);
                }
            }
        }
        else
        {
            var prefix = JobStatsKeys.AppPrefix + ":" + JobStatsKeys.Sanitize(application) + ":";
            foreach (var row in await LoadMergedStatsAsync(prefix))
            {
                if (JobStatsKeys.TryParseApp(row.Key, out _, out var dim, out var id, out var token))
                {
                    Bucket(dim, id).Add(token, row.Value);
                }
            }
        }

        return new JobExecutionMetricsModel
        {
            ByType = Project(byType),
            ByHandler = Project(byHandler),
        };
    }

    // Per-queue queue-wait (avg + p95/p99 from the qwait: Counter→Statistic fold, reusing the same
    // ExecutionAccumulator/percentile walk as job-execution metrics) merged with the latest backlog gauge
    // (qbacklog: Statistic, upserted by BacklogSampler). Like job-execution metrics these survive Job-row
    // cleanup. A null application reads the app-agnostic families (percentiles populated); a supplied
    // application reads the disjoint per-app slice (no histogram → percentiles 0). §8.26.
    public async Task<QueueMetricsModel> GetQueueMetrics(string? application = null)
    {
        var wait = new Dictionary<string, ExecutionAccumulator>(StringComparer.Ordinal);
        var depth = new Dictionary<string, long>(StringComparer.Ordinal);
        var oldest = new Dictionary<string, long>(StringComparer.Ordinal);

        ExecutionAccumulator WaitFor(string queue)
        {
            if (!wait.TryGetValue(queue, out var acc))
            {
                acc = new ExecutionAccumulator();
                wait[queue] = acc;
            }

            return acc;
        }

        // Queue-wait is executor-attributed, so it reads the app-agnostic or the per-app slice.
        if (application is null)
        {
            foreach (var row in await LoadMergedStatsAsync(QueueWaitKeys.Prefix + ":"))
            {
                if (QueueWaitKeys.TryParsePct(row.Key, out var pctQueue, out var upperMs))
                {
                    WaitFor(pctQueue).AddBucket(upperMs, row.Value);
                }
                else if (QueueWaitKeys.TryParseTotal(row.Key, out var queue, out var token))
                {
                    WaitFor(queue).Add(token, row.Value);
                }
            }
        }
        else
        {
            var app = QueueWaitKeys.Sanitize(application);
            foreach (var row in await LoadMergedStatsAsync(QueueWaitKeys.AppPrefix + ":" + app + ":"))
            {
                if (QueueWaitKeys.TryParseApp(row.Key, out _, out var queue, out var token))
                {
                    WaitFor(queue).Add(token, row.Value);
                }
            }
        }

        // Backlog is a queue-global signal (not application-attributable, §8.23), so it's always read from the
        // global qbacklog: family — the app-filtered view shows the queue's overall backlog alongside that
        // app's own wait latency.
        foreach (var row in await LoadMergedStatsAsync(QueueBacklogKeys.Prefix + ":"))
        {
            if (QueueBacklogKeys.TryParseTotal(row.Key, out var queue, out var token))
            {
                AddBacklog(depth, oldest, queue, token, row.Value);
            }
        }

        var queues = wait.Keys
            .Union(depth.Keys, StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .Select(queue =>
            {
                var acc = wait.GetValueOrDefault(queue) ?? new ExecutionAccumulator();
                var (p95, p99) = acc.Percentiles();

                return new QueueMetricModel
                {
                    Queue = queue,
                    ClaimedCount = acc.ExecutedCount,
                    AvgWaitMs = acc.AvgDurationMs,
                    P95WaitMs = p95,
                    P99WaitMs = p99,
                    BacklogDepth = depth.GetValueOrDefault(queue),
                    OldestAgeSeconds = oldest.GetValueOrDefault(queue),
                };
            })
            .ToList();

        return new QueueMetricsModel { Queues = queues };
    }

    private static void AddBacklog(Dictionary<string, long> depth, Dictionary<string, long> oldest, string queue, string token, long value)
    {
        if (string.Equals(token, QueueBacklogKeys.DepthToken, StringComparison.Ordinal))
        {
            depth[queue] = value;
        }
        else if (string.Equals(token, QueueBacklogKeys.OldestAgeToken, StringComparison.Ordinal))
        {
            oldest[queue] = value;
        }
    }

    private async Task<IEnumerable<KeyValueRow>> LoadMergedStatsAsync(string prefix)
    {
        var aggregated = await _context.Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith(prefix))
            .Select(x =>
                new
                {
                    x.Key,
                    x.Value,
                })
            .ToListAsync();

        var pending = await _context.Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith(prefix))
            .GroupBy(x => x.Key)
            .Select(g =>
                new
                {
                    Key = g.Key,
                    Value = g.Sum(c => (long)c.Value),
                })
            .ToListAsync();

        return aggregated
            .Concat(pending)
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .Select(g => new KeyValueRow(g.Key, g.Sum(x => x.Value)));
    }

    private static IReadOnlyList<JobExecutionStatModel> Project(Dictionary<string, ExecutionAccumulator> map)
    {
        return
        [
            .. map
                .OrderByDescending(x => x.Value.ExecutedCount)
                .ThenBy(x => x.Key, StringComparer.Ordinal)
                .Select(x =>
                {
                    var (p95, p99) = x.Value.Percentiles();

                    return new JobExecutionStatModel
                    {
                        Identifier = x.Key,
                        ExecutedCount = x.Value.ExecutedCount,
                        ErrorCount = x.Value.Errors,
                        ErrorRate = x.Value.ErrorRate,
                        AvgDurationMs = x.Value.AvgDurationMs,
                        P95DurationMs = p95,
                        P99DurationMs = p99,
                    };
                }),
        ];
    }

    // The jobs of one state (rule 6.15: the state goes out as a literal), unordered.
    private IQueryable<Job> JobsInState(State state, string? application)
    {
        var jobs = Jobs()
            .InState(state);

        // Enqueued: exclude future-scheduled jobs (those show under Scheduled)
        if (state == State.Enqueued)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            jobs = jobs.Where(x => x.ScheduleTime <= now);
        }

        // Optional per-application (creator/provenance) filter for the multi-app dashboard (§8.19).
        if (!string.IsNullOrEmpty(application))
        {
            jobs = jobs.Where(x => x.Application == application);
        }

        return jobs;
    }

    // The states whose lists offer the queue filter. Completed and Deleted are left out as the finished history, usually
    // the largest states. The filter is NOT index-backed in general: only Enqueued's claim index has the queue. On
    // Scheduled, Processing, Awaiting and Failed, a queue predicate or a count per queue reads every row in the state.
    private static bool IsQueueFilterState(State state)
        => state is State.Enqueued or State.Scheduled or State.Processing or State.Awaiting or State.Failed;

    private static IQueryable<Job> InQueues(IQueryable<Job> jobs, IReadOnlyList<string>? queues)
    {
        if (queues is null || queues.Count == 0)
        {
            return jobs;
        }

        var names = queues.ToArray();

        return jobs.Where(x => EF.Parameter(names).Contains(x.Queue));
    }

    private static IQueryable<JobModel> SelectListModel(IQueryable<Job> jobs)
    {
        return jobs
            .Select(x =>
                new JobModel
                {
                    Id = x.Id,
                    CurrentState = x.CurrentState,
                    CancellationMode = x.CancellationMode,
                    HandlerType = x.HandlerType,
                    CreateTime = x.CreateTime,
                    Message = x.Message,
                    ScheduleTime = x.ScheduleTime,
                    Type = x.Type,
                    Queue = x.Queue,
                });
    }

    // Accumulates one job type / handler's execution metrics from its parsed jobstat counter rows: the
    // execution count (succeeded + failed), error count (failed), summed duration, and — for the app-agnostic
    // read — the latency histogram. The "dur" token folds into DurationSum, never the execution Total, so the
    // average is sum ÷ executions.
    private sealed class ExecutionAccumulator
    {
        private readonly Dictionary<int, long> _buckets = [];

        public long ExecutedCount { get; private set; }

        public long Errors { get; private set; }

        public long DurationSum { get; private set; }

        public double AvgDurationMs => ExecutedCount == 0 ? 0 : (double)DurationSum / ExecutedCount;

        public double ErrorRate => ExecutedCount == 0 ? 0 : (double)Errors / ExecutedCount;

        public void Add(string token, long value)
        {
            if (string.Equals(token, JobStatsKeys.DurationToken, StringComparison.Ordinal))
            {
                DurationSum += value;

                return;
            }

            ExecutedCount += value;

            if (string.Equals(token, JobStatsKeys.FailedToken, StringComparison.Ordinal))
            {
                Errors += value;
            }
        }

        public void AddBucket(int upperMs, long value) => _buckets[upperMs] = _buckets.GetValueOrDefault(upperMs) + value;

        // p95 / p99 over the latency histogram: the percentile for quantile q over N samples is the upper
        // bound of the smallest bucket whose cumulative count reaches ceil(q*N). The overflow bucket
        // (int.MaxValue) reports the last real bound as a displayable floor. Mirrors AdapterQueryService.
        public (double P95, double P99) Percentiles()
        {
            var total = _buckets.Values.Sum();
            if (total == 0)
            {
                return (0, 0);
            }

            return (Quantile(total, 0.95), Quantile(total, 0.99));
        }

        private double Quantile(long total, double q)
        {
            var threshold = (long)Math.Ceiling(q * total);
            long cumulative = 0;

            foreach (var bound in JobStatsKeys.Buckets)
            {
                cumulative += _buckets.GetValueOrDefault(bound);

                if (cumulative >= threshold)
                {
                    return bound == int.MaxValue ? JobStatsKeys.Buckets[^2] : bound;
                }
            }

            return JobStatsKeys.Buckets[^2];
        }
    }

    private readonly record struct KeyValueRow(string Key, long Value);

    /// <summary>
    /// Carries <c>Metadata</c> out of the paged query so the attempt count can be parsed in memory (one
    /// page, 20 rows) instead of in SQL. Kept off <see cref="JobModel"/> deliberately: the raw blob holds
    /// mutex and rate-limit keys that must never reach the dashboard (§1.2).
    /// </summary>
    private sealed class RetryingJobRow
    {
        public Guid Id { get; set; }

        public State CurrentState { get; set; }

        public CancellationMode CancellationMode { get; set; }

        public string? HandlerType { get; set; }

        public DateTime CreateTime { get; set; }

        public string? Message { get; set; }

        public DateTime ScheduleTime { get; set; }

        public string? Type { get; set; }

        public string? Metadata { get; set; }
    }
}

// Event types of the row that ends a job (worker finalization, a delete or cancel request, recovery).
// Sourced from the State enum via nameof so adding a new terminal state surfaces the rename here.
// The IsTerminalState helper in JobQueryService is the paired check on the State side.
// Non-generic peer class because a static field on a generic type would be duplicated
// per closed type (S2743).
internal static class TerminalEvents
{
    public static readonly string[] EventTypes =
    [
        nameof(State.Completed),
        nameof(State.Failed),
        nameof(State.Deleted),

        // The final row of a running job a delete request ended (CancelledFinalization: the worker's cancelled
        // arm and StaleJobRecovery). The job is Deleted; its row is not named after the state.
        JobLogEventTypes.Cancelled,
    ];
}
