using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Warp.Core.Concurrency;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Helper;
using Warp.Core.Logging;
using Warp.Core.Models;
using Warp.Core.Notifications;

namespace Warp.Core.Services;

public interface IJobCommandService
{
    /// <summary>
    /// Cancels a running job: its handler's <c>CancellationToken</c> is cancelled and, once the handler has
    /// stopped, the job ends <c>Failed</c> with <see cref="OutcomeReason.Cancelled"/>. It is not retried,
    /// whatever its retry budget, and it stays until it is requeued or deleted. A job that is not
    /// <c>Processing</c> is left as it is, as is one whose deletion is already pending and a running message or
    /// batch, which ends when its children do (see <see cref="CancelBatch"/>); a handler that ignores
    /// its token and finishes ends <c>Completed</c>. Throws <see cref="ArgumentException"/> when the job does
    /// not exist. Use <see cref="DeleteJob"/> to stop a running job and delete it.
    /// </summary>
    Task CancelJob(Guid jobId);

    Task DeleteJob(Guid jobId);

    Task RequeueJob(Guid jobId);

    Task<BulkResultModel> BulkDeleteJobs(Guid[] jobIds);

    Task<BulkResultModel> BulkRequeueJobs(Guid[] jobIds);

    Task<BulkResultModel> DeleteFailedJobsByType(string type);

    Task<BulkResultModel> RequeueFailedJobsByType(string type);

    Task<BulkResultModel> CancelBatch(Guid batchId);
}

internal sealed class JobCommandService<TContext> : IJobCommandService
    where TContext : DbContext
{
    private const int MaxChunkAttempts = 3;

    private readonly DbContext _context;
    private readonly TimeProvider _timeProvider;
    private readonly WarpConfiguration _configuration;
    private readonly IWarpNotificationTransport _notificationTransport;
    private readonly IWarpSqlQueries<TContext> _sqlQueries;
    private readonly ServerTaskSignals<TContext> _signals;
    private readonly IDatabaseExceptionClassifier _classifier;

    // The Warp context (rule 2.14): AddWarp passes IWarpContext.Context, a lease of Warp's own context that only Warp's
    // services track anything in, so every command starts from an empty change tracker (StartCommand) and a bulk chunk
    // rolled back to break a deadlock is retried (the classifier).
    public JobCommandService(DbContext context, TimeProvider timeProvider, IOptions<WarpConfiguration> configuration, IWarpNotificationTransport notificationTransport, IWarpSqlQueries<TContext> sqlQueries, ServerTaskSignals<TContext> signals, IDatabaseExceptionClassifier classifier)
    {
        _classifier = classifier;
        _context = context;
        _timeProvider = timeProvider;
        _configuration = configuration.Value;
        _notificationTransport = notificationTransport;
        _sqlQueries = sqlQueries;
        _signals = signals;
    }

    public async Task CancelJob(Guid jobId)
    {
        StartCommand();
        await using var transaction = await _context.Database.BeginTransactionAsync();

        var job = await _sqlQueries.LockJobByIdWaitAsync(_context, jobId, default);

        if (job == null)
        {
            await transaction.RollbackAsync();
            throw new ArgumentException("Job not found.", nameof(jobId));
        }

        // Only a running job can be cancelled: one that is not running has no handler to stop, and failing a
        // job that never ran would count a failure that did not happen. A pending delete is the stronger
        // request and stays; a pending cancel needs no second log row. A running message or batch has no
        // handler either: no worker watches it, so the mark would never be read, and the Orchestrator ends it
        // from its children (rule 2.1).
        if (job.CurrentState != State.Processing || job.CancellationMode != CancellationMode.None || job.Kind != JobKind.Job)
        {
            await transaction.RollbackAsync();
            return;
        }

        // The worker reads the mode back through its group's RunningJobMonitor, cancels the handler's token
        // and, because the mode is GracefulFail and not Graceful, ends the job Failed instead of Deleted.
        job.CancellationMode = CancellationMode.GracefulFail;

        await _context.Set<JobLog>().AddAsync(new JobLog
        {
            JobId = job.Id,
            EventType = JobLogEventTypes.CancellationRequested,
            Timestamp = _timeProvider.GetUtcNow().UtcDateTime,
            Level = "Information",
            Message = $"Cancellation requested for job {job.Id}: it will be marked failed and not retried",
        });
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task DeleteJob(Guid jobId)
    {
        StartCommand();
        await using var transaction = await _context.Database.BeginTransactionAsync();

        var job = await _sqlQueries.LockJobByIdWaitAsync(_context, jobId, default);

        if (job == null)
        {
            await transaction.RollbackAsync();
            throw new ArgumentException("Job not found.", nameof(jobId));
        }

        // A running message or batch is the Orchestrator's to end, from its children, as RequeueJob leaves it too:
        // no worker would read a mark on it, so it would only show "Cancelling..." until its children settled and
        // then end as they did. A batch is stopped with CancelBatch.
        if (job.CurrentState == State.Deleted || (job.CurrentState == State.Processing && job.Kind != JobKind.Job))
        {
            await transaction.RollbackAsync();
            return;
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // Processing jobs: signal graceful cancellation instead of immediate state change.
        // The worker will detect this via its group's RunningJobMonitor and set the final state.
        if (job.CurrentState == State.Processing)
        {
            job.CancellationMode = CancellationMode.Graceful;

            await _context.Set<JobLog>().AddAsync(new JobLog
            {
                JobId = job.Id,
                EventType = JobLogEventTypes.CancellationRequested,
                Timestamp = now,
                Level = "Information",
                Message = $"Graceful cancellation requested for job {job.Id}",
            });
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return;
        }

        job.CurrentState = State.Deleted;
        job.ExpireAt = now.Add(_configuration.JobExpirationTimeout);

        AddStatCounters(OutcomeStatKeys.Deleted, 1);

        await _context.Set<JobLog>().AddAsync(new JobLog
        {
            JobId = job.Id,
            EventType = JobLogEventTypes.Deleted,
            Timestamp = now,
            Level = "Information",
            Message = $"Job {job.Id} was deleted",
        });
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();

        Guid[] parents = job.ParentJobId is { } parent ? [parent] : [];
        await AnnounceFinalizedAsync(parents, [job.Id]);
    }

    // A deleted job is settled work: it can be what completes its batch or message, and a continuation
    // may be waiting on it. The Orchestrator checks what a wake names and sweeps the rest only once per
    // OrchestrationInterval (rule 6.11), so a delete names its jobs and their parents like a worker
    // does. After the commit, never inside the transaction.
    private Task AnnounceFinalizedAsync(IReadOnlyCollection<Guid> parents, IReadOnlyCollection<Guid> deleted) =>
        NotificationDispatch.DispatchAsync(
            [new Notification(NotificationKind.JobFinalized, FinalizedParentsPayload.Encode(parents, deleted))],
            _signals,
            _notificationTransport);

    public async Task RequeueJob(Guid jobId)
    {
        // A requeued run of a recurring job claims its definition's Version (ClaimRecurringRunAsync): a scheduler
        // pass or a trigger that saved first makes the save fail, and the next attempt sees that run alive. The last
        // attempt's conflict is not caught, so the loop never ends without a save, a return or a throw.
        var attempt = 1;
        while (true)
        {
            try
            {
                var requeued = await RequeueAttemptAsync(jobId);

                if (requeued is not null)
                {
                    await AnnounceRequeueAsync(requeued);
                }

                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxChunkAttempts)
            {
                attempt++;
            }
        }
    }

    // One attempt at RequeueJob, in a transaction of its own: the job it requeued, or null when it left it as it was.
    private async Task<Job?> RequeueAttemptAsync(Guid jobId)
    {
        StartCommand();
        await using var transaction = await _context.Database.BeginTransactionAsync();

        var job = await _sqlQueries.LockJobByIdWaitAsync(_context, jobId, default);

        if (job == null)
        {
            await transaction.RollbackAsync();
            throw new ArgumentException("Job not found.", nameof(jobId));
        }

        if (job.CurrentState == State.Enqueued)
        {
            await transaction.RollbackAsync();
            return null;
        }

        // Can't requeue a Processing job — worker is still executing it.
        // Use CancelJob to stop it (it ends Failed and can then be requeued), or DeleteJob to stop and delete it.
        if (job.CurrentState == State.Processing)
        {
            await transaction.RollbackAsync();
            return null;
        }

        // After the job's lock and before its parent's: the definition is written only by this save.
        await ClaimRecurringRunAsync(job.Id);

        job.CurrentState = State.Enqueued;
        job.ScheduleTime = _timeProvider.GetUtcNow().UtcDateTime;
        job.ExpireAt = null;

        // An operator's requeue starts the job afresh: a crash recovery's wait for an earlier run's slot no longer
        // applies, so a Skip-mode refusal deletes it again (#585).
        var cleared = RecoveryStamp.ClearedOrNull(job.Metadata, out var stampCleared);
        if (stampCleared)
        {
            job.Metadata = cleared;
        }

        // Restore parent counters so they wait for this job again
        Job? parent = null;
        if (job.ParentJobId != null)
        {
            parent = await _sqlQueries.LockJobByIdWaitAsync(_context, job.ParentJobId.Value, default);
            if (parent != null)
            {
                parent.JobCount++;

                // Only a message or a batch is ended again from its children (the Orchestrator); a job that a
                // continuation hangs off has run and stays as it ended, or nothing would ever end it.
                if (parent.Kind != JobKind.Job && (parent.CurrentState == State.Completed || parent.CurrentState == State.Failed))
                {
                    parent.CurrentState = parent.Kind == JobKind.Batch ? State.Awaiting : State.Processing;
                    parent.ExpireAt = null;
                }
            }
        }

        // Only clear HandlerType for direct jobs — message-spawned jobs need it to re-execute the correct handler
        if (parent == null || parent.Kind != JobKind.Message)
        {
            job.HandlerType = null;
        }

        // One Requeued log row ⇒ one requeue event. The counter must agree with the log exactly, which is
        // why every requeue-writing path counts the rows it actually flipped rather than a separate tally.
        AddRequeueCounters(OutcomeReason.Manual, 1);

        await _context.Set<JobLog>().AddAsync(new JobLog
        {
            JobId = job.Id,
            EventType = JobLogEventTypes.Requeued,
            Timestamp = _timeProvider.GetUtcNow().UtcDateTime,
            Level = "Information",
            Message = $"Job {job.Id} was requeued",
        });
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();

        return job;
    }

    private async Task AnnounceRequeueAsync(Job job)
    {
        // The always-on meter moves with the DB counter — a manual requeue is one of the two reasons an
        // Otel-only deployment (JobMetricsSink = Otel, no stats: rows) most needs visible after an incident.
        // Post-commit, so the meter never records a requeue a rollback undid.
        var queue = WarpQueues.OrDefault(job.Queue);
        WarpTelemetry.RecordJobRequeued(
            job.Type,
            queue,
            OutcomeReasonTokens.For(OutcomeReason.Manual),
            _configuration.ApplicationName);

        // Requeue lands the row in Enqueued with ScheduleTime=now — wake dispatcher / bare workers immediately.
        await NotificationDispatch.DispatchAsync(
            [new Notification(NotificationKind.JobEnqueued, queue)],
            _signals,
            _notificationTransport);
    }

    public async Task<BulkResultModel> BulkDeleteJobs(Guid[] jobIds)
    {
        var result = new BulkResultModel();

        if (jobIds.Length == 0)
        {
            return result;
        }

        // Dedupe, and count each id as often as it was passed, each time as its own outcome: matches
        // 1-by-1, where repeating a deleted id is a no-op success and repeating a skipped one (missing, a
        // running parent) is skipped again. The totals stay at jobIds.Length.
        var passed = jobIds.CountBy(x => x).ToDictionary(x => x.Key, x => x.Value);
        var uniqueIds = passed.Keys.ToArray();

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var expireAt = now.Add(_configuration.JobExpirationTimeout);

        // Chunk to keep parameter counts under SQL Server's 2100 limit and to bound lock footprint.
        const int chunkSize = 500;

        foreach (var chunk in uniqueIds.Chunk(chunkSize))
        {
            var (chunkResult, deletedIds, parentsOfDeleted) = await DeleteChunkAsync(chunk, passed, now, expireAt);
            result.Succeeded += chunkResult.Succeeded;
            result.Skipped += chunkResult.Skipped;

            if (deletedIds.Count > 0)
            {
                await AnnounceFinalizedAsync(parentsOfDeleted, deletedIds);
            }
        }

        return result;
    }

    // One chunk of BulkDeleteJobs, in a transaction of its own: what it counted, deleted and whose parents to wake.
    private async Task<(BulkResultModel Result, List<Guid> Deleted, HashSet<Guid> Parents)> DeleteChunkAsync(
        Guid[] chunk,
        Dictionary<Guid, int> passed,
        DateTime now,
        DateTime expireAt)
    {
        // Pick what this call can change from a plain read, lock only that, in id order (as BulkRequeueJobs does),
        // and read it again under the lock: every row counted, logged or updated below is then one this call holds.
        // A job read without the lock could be deleted by another caller before the update and still be counted,
        // logged and announced here; a job committed after the lock statement would be read without being locked.
        // Rows this call cannot change (missing, already Deleted, a running message or batch) are never locked, so a
        // parent left as it is does not join the lock order of its children: RequeueJob locks a child before its
        // parent. A deadlock that remains (a parent and its child both changed here) is retried from the lock on,
        // never from this read: the caller that won may have requeued a job this call saw failed.
        var seen = await RetryOnDeadlockAsync(() => _context.Set<Job>()
            .AsNoTracking()
            .Where(x => chunk.Contains(x.Id))
            .Select(x =>
                new
                {
                    x.Id,
                    x.CurrentState,
                    x.Kind,
                })
            .ToListAsync());

        // IDs missing from the DB count as Skipped (matches per-row ArgumentException behavior).
        var found = seen.Select(x => x.Id).ToHashSet();
        var skipped = TimesPassed(passed, chunk.Where(x => !found.Contains(x)));

        // Already-Deleted matches the single-job no-op success path.
        var succeeded = TimesPassed(passed, seen.Where(x => x.CurrentState == State.Deleted).Select(x => x.Id));
        skipped += TimesPassed(passed, seen.Where(x => IsRunningParent(x.CurrentState, x.Kind)).Select(x => x.Id));

        var candidates = seen
            .Where(x => x.CurrentState != State.Deleted)
            .Where(x => !IsRunningParent(x.CurrentState, x.Kind))
            .ToDictionary(x => x.Id, x => x.CurrentState);
        if (candidates.Count == 0)
        {
            return (new BulkResultModel { Succeeded = succeeded, Skipped = skipped }, [], []);
        }

        var (result, deletedIds, parentsOfDeleted) = await RetryOnDeadlockAsync(() => DeleteCandidatesAsync(candidates, passed, now, expireAt));
        result.Succeeded += succeeded;
        result.Skipped += skipped;

        return (result, deletedIds, parentsOfDeleted);
    }

    // One attempt at a chunk: lock the candidates (id -> the state the call first read it in), read them again and write.
    private async Task<(BulkResultModel Result, List<Guid> Deleted, HashSet<Guid> Parents)> DeleteCandidatesAsync(
        Dictionary<Guid, State> candidates,
        Dictionary<Guid, int> passed,
        DateTime now,
        DateTime expireAt)
    {
        var result = new BulkResultModel();
        var parentsOfDeleted = new HashSet<Guid>();
        var deletedIds = new List<Guid>();

        StartCommand();
        await using var transaction = await _context.Database.BeginTransactionAsync();
        var candidateIds = candidates.Keys.Order().ToList();
        await _sqlQueries.LockJobsByIdWaitAsync(_context, candidateIds, default);

        var snapshot = await _context.Set<Job>()
            .AsNoTracking()
            .Where(x => candidateIds.Contains(x.Id))
            .Select(x =>
                new
                {
                    x.Id,
                    x.CurrentState,
                    x.ParentJobId,
                })
            .ToListAsync();

        // Between the two reads a candidate can have been removed (skipped, as a missing id), deleted by another
        // caller (the no-op success), or moved on: requeued, finished, started. A job that moved on is skipped, as
        // the single conditional UPDATE on the state it was read in skipped it before: the caller asked to delete the
        // job it saw, not the work it has become since (CancelBatch must not delete a child that just completed).
        var locked = snapshot.Select(x => x.Id).ToHashSet();
        result.Skipped += TimesPassed(passed, candidateIds.Where(x => !locked.Contains(x)));
        result.Succeeded += TimesPassed(passed, snapshot.Where(x => x.CurrentState == State.Deleted).Select(x => x.Id));
        result.Skipped += TimesPassed(passed, snapshot
            .Where(x => x.CurrentState != State.Deleted)
            .Where(x => x.CurrentState != candidates[x.Id])
            .Select(x => x.Id));

        var groups = snapshot
            .Where(x => x.CurrentState != State.Deleted)
            .Where(x => x.CurrentState == candidates[x.Id])
            .GroupBy(x => x.CurrentState)
            .ToList();

        if (groups.Count == 0)
        {
            await transaction.RollbackAsync();
            return (result, deletedIds, parentsOfDeleted);
        }

        foreach (var group in groups)
        {
            var sourceState = group.Key;
            var changed = group
                .OrderBy(x => x.Id)
                .ToList();

            // The rows are locked, so the state predicate holds for every one of them; it stays as the statement's
            // own guard.
            var ids = changed.ConvertAll(x => x.Id);

            // Processing jobs don't flip state here: we signal graceful cancellation and let RunningJobMonitor pick it
            // up — same contract as the single-job path.
            if (sourceState == State.Processing)
            {
                await _context.Set<Job>()
                    .Where(x => ids.Contains(x.Id))
                    .Where(x => x.CurrentState == State.Processing)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(j => j.CancellationMode, CancellationMode.Graceful));

                foreach (var id in ids)
                {
                    _context.Set<JobLog>().Add(new JobLog
                    {
                        JobId = id,
                        EventType = JobLogEventTypes.CancellationRequested,
                        Timestamp = now,
                        Level = "Information",
                        Message = $"Graceful cancellation requested for job {id}",
                    });
                }
            }
            else
            {
                await _context.Set<Job>()
                    .Where(x => ids.Contains(x.Id))
                    .Where(x => x.CurrentState == sourceState)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(j => j.CurrentState, State.Deleted)
                        .SetProperty(j => j.ExpireAt, expireAt));

                foreach (var id in ids)
                {
                    _context.Set<JobLog>().Add(new JobLog
                    {
                        JobId = id,
                        EventType = JobLogEventTypes.Deleted,
                        Timestamp = now,
                        Level = "Information",
                        Message = $"Job {id} was deleted",
                    });
                }

                deletedIds.AddRange(ids);
                parentsOfDeleted.UnionWith(changed
                    .Where(x => x.ParentJobId != null)
                    .Select(x => x.ParentJobId!.Value));

                // Only the delete is counted, once per job deleted. The source state's counter is NOT rewritten —
                // those jobs really did succeed / fail, and deleting them afterwards does not un-happen it.
                AddStatCounters(OutcomeStatKeys.Deleted, ids.Count);
            }

            result.Succeeded += TimesPassed(passed, ids);
        }

        await _context.SaveChangesAsync();
        await transaction.CommitAsync();

        return (result, deletedIds, parentsOfDeleted);
    }

    // A transaction of a bulk call that the database rolled back to break a deadlock (or a serialization failure) is
    // run again, up to MaxChunkAttempts times: lock, read under the lock, write. What the call picked from its first
    // read stays, with the states it read: a job the other caller changed meanwhile is skipped, as without a deadlock.
    // Lock order alone cannot rule a deadlock out: RequeueJob locks a child before its parent, a bulk call locks its
    // rows in id order, and a parent can start running again (a child requeued) between a bulk call's read and its
    // lock. When the attempts run out the error reaches the caller; every attempt was rolled back whole, chunks
    // committed before it stay. Each attempt starts from an empty change tracker (StartCommand).
    // A concurrency conflict is retried too: it is a recurring definition's Version claim (ClaimRecurringRunsAsync, the
    // only token a chunk saves), a scheduler pass or a trigger started a run first, and the next attempt sees it alive.
    private async Task<T> RetryOnDeadlockAsync<T>(Func<Task<T>> attemptAsync)
    {
        var attempt = 1;
        while (true)
        {
            try
            {
                return await attemptAsync();
            }
            catch (Exception ex) when (attempt < MaxChunkAttempts && (_classifier.IsTransientDeadlock(ex) || ex is DbUpdateConcurrencyException))
            {
                attempt++;
            }
        }
    }

    // #238: cancel a batch — cancel/delete every DESCENDANT job that hasn't finished yet. Terminal jobs
    // (Completed/Failed/Deleted) are left as-is; the rest go through BulkDeleteJobs (deletes
    // Enqueued/Scheduled/Awaiting, signals graceful cancellation for Processing). Traversal is transitive
    // via ParentJobId (§2.1) so a nested batch or a continuation chain hanging off a batch child is also
    // cancelled — we walk through terminal jobs too, since a Completed child can have pending continuations.
    // The batch parent is not touched directly — the Orchestrator finalizes it once its children settle.
    public async Task<BulkResultModel> CancelBatch(Guid batchId)
    {
        var kind = await _context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == batchId)
            .Select(x => (JobKind?)x.Kind)
            .FirstOrDefaultAsync()
            ?? throw new ArgumentException("Batch not found.", nameof(batchId));

        if (kind != JobKind.Batch)
        {
            throw new ArgumentException("Job is not a batch.", nameof(batchId));
        }

        var toCancel = new List<Guid>();
        var seen = new HashSet<Guid> { batchId };
        var frontier = new List<Guid> { batchId };

        // Breadth-first over ParentJobId. Each level's parent-id IN-list is chunked to stay under the SQL
        // Server 2100-parameter limit; the seen-set guards against a pathological parent cycle.
        while (frontier.Count > 0)
        {
            var nextFrontier = new List<Guid>();

            foreach (var chunk in frontier.Chunk(500))
            {
                var children = await _context.Set<Job>()
                    .AsNoTracking()
                    .Where(x => x.ParentJobId != null)
                    .Where(x => chunk.Contains(x.ParentJobId!.Value))
                    .Select(x =>
                        new
                        {
                            x.Id,
                            x.CurrentState,
                        })
                    .ToListAsync();

                foreach (var child in children)
                {
                    if (!seen.Add(child.Id))
                    {
                        continue;
                    }

                    nextFrontier.Add(child.Id);

                    if (child.CurrentState != State.Completed
                        && child.CurrentState != State.Failed
                        && child.CurrentState != State.Deleted)
                    {
                        toCancel.Add(child.Id);
                    }
                }
            }

            frontier = nextFrontier;
        }

        return await BulkDeleteJobs([.. toCancel]);
    }

    public Task<BulkResultModel> BulkRequeueJobs(Guid[] jobIds) => BulkRequeueAsync(jobIds, []);

    // BulkRequeueJobs, adding to refused the recurring runs it refused (they stay as they were).
    private async Task<BulkResultModel> BulkRequeueAsync(Guid[] jobIds, HashSet<Guid> refused)
    {
        var result = new BulkResultModel();

        if (jobIds.Length == 0)
        {
            return result;
        }

        // Dedupe — matches 1-by-1 where repeating an ID after the first requeue is a no-op
        // success (state is already Enqueued). Credit each duplicate to Succeeded so totals
        // stay at jobIds.Length, except a refused recurring run's: it stays as it was, so every
        // time it was passed is skipped (moved back below).
        var passed = jobIds.CountBy(x => x).ToDictionary(x => x.Key, x => x.Value);
        var uniqueIds = passed.Keys.ToArray();
        result.Succeeded += jobIds.Length - uniqueIds.Length;

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var queuesToNotify = new HashSet<string>(StringComparer.Ordinal);

        const int chunkSize = 500;

        foreach (var chunk in uniqueIds.Chunk(chunkSize))
        {
            var (chunkResult, queues, flippedForMeter, chunkRefused) = await RequeueChunkAsync(chunk, now);
            refused.UnionWith(chunkRefused);
            var refusedDuplicates = TimesPassed(passed, chunkRefused) - chunkRefused.Count;
            result.Succeeded += chunkResult.Succeeded - refusedDuplicates;
            result.Skipped += chunkResult.Skipped + refusedDuplicates;
            queuesToNotify.UnionWith(queues);

            foreach (var (type, jobQueue) in flippedForMeter)
            {
                WarpTelemetry.RecordJobRequeued(
                    type,
                    jobQueue,
                    OutcomeReasonTokens.For(OutcomeReason.Manual),
                    _configuration.ApplicationName);
            }
        }

        if (queuesToNotify.Count > 0)
        {
            var notifications = queuesToNotify
                .Select(q => new Notification(NotificationKind.JobEnqueued, q))
                .ToArray();
            await NotificationDispatch.DispatchAsync(notifications, _signals, _notificationTransport);
        }

        return result;
    }

    // One chunk of BulkRequeueJobs, in a transaction of its own: what it counted, the queues to wake and the requeues
    // to meter once it committed.
    private async Task<(BulkResultModel Result, HashSet<string> Queues, List<(string? Type, string Queue)> Flipped, HashSet<Guid> Refused)> RequeueChunkAsync(Guid[] chunk, DateTime now)
    {
        // Read once, outside the retried part (as the bulk delete): the caller that won a deadlock may have deleted a
        // job this call saw failed.
        var snapshot = await RetryOnDeadlockAsync(() => _context.Set<Job>()
            .AsNoTracking()
            .Where(x => chunk.Contains(x.Id))
            .Select(x => new RequeueCandidate(x.Id, x.CurrentState, x.ParentJobId, x.Queue))
            .ToListAsync());

        var skipped = chunk.Length - snapshot.Count;

        // already-Enqueued and Processing match the single-job no-op success path.
        var succeeded = snapshot.Count(x => x.CurrentState == State.Enqueued || x.CurrentState == State.Processing);

        var requeueable = snapshot
            .Where(x => x.CurrentState != State.Enqueued && x.CurrentState != State.Processing)
            .ToList();

        if (requeueable.Count == 0)
        {
            return (new BulkResultModel { Succeeded = succeeded, Skipped = skipped }, [], [], []);
        }

        // Pre-fetch parent kinds (lock-free) so the child UPDATE step can decide HandlerType
        // clearing without holding any parent lock. Job.Kind is immutable after creation,
        // so reading it without a lock is safe.
        var parentIds = requeueable
            .Where(x => x.ParentJobId != null)
            .Select(x => x.ParentJobId!.Value)
            .Distinct()
            .ToArray();

        var parentKinds = parentIds.Length == 0
            ? []
            : await RetryOnDeadlockAsync(() => _context.Set<Job>()
                .AsNoTracking()
                .Where(p => parentIds.Contains(p.Id))
                .Select(p =>
                    new
                    {
                        p.Id,
                        p.Kind,
                    })
                .ToDictionaryAsync(x => x.Id, x => x.Kind));

        var (result, queues, flippedForMeter, refused) = await RetryOnDeadlockAsync(() => RequeueCandidatesAsync(requeueable, parentKinds, now));
        result.Succeeded += succeeded;
        result.Skipped += skipped;

        return (result, queues, flippedForMeter, refused);
    }

    // One attempt at a chunk: lock the jobs, in the state the call first read them in, and requeue those still in it.
    private async Task<(BulkResultModel Result, HashSet<string> Queues, List<(string? Type, string Queue)> Flipped, HashSet<Guid> Refused)> RequeueCandidatesAsync(
        List<RequeueCandidate> requeueable,
        Dictionary<Guid, JobKind> parentKinds,
        DateTime now)
    {
        var result = new BulkResultModel();
        var queues = new HashSet<string>(StringComparer.Ordinal);

        // (Type, Queue) of every row this chunk flips, buffered so the always-on meter fires only
        // after the commit below makes those requeues real.
        var flippedForMeter = new List<(string? Type, string Queue)>();
        var queueById = requeueable.ToDictionary(x => x.Id, x => WarpQueues.OrDefault(x.Queue));

        StartCommand();
        await using var transaction = await _context.Database.BeginTransactionAsync();

        // Every row this chunk may flip is locked first, in id order, in one statement: the order two
        // concurrent bulk requeues (or a bulk and a single requeue) take row locks in must not depend
        // on how they group the rows by state and parent, nor on the plan the database picks for the
        // UPDATEs below. On a small table SQL Server ran those through a secondary index, and two bulk
        // requeues deadlocked. Parents are locked after their children, as in the single RequeueJob.
        await _sqlQueries.LockJobsByIdWaitAsync(_context, [.. requeueable.Select(x => x.Id).Order()], default);

        // Runs of a recurring job whose definition has another run alive are refused and counted skipped, read under
        // the jobs' locks; the definitions of the rest are claimed in this chunk's save (lock order: jobs, parents,
        // definitions, as in RequeueJob).
        var refused = await ClaimRecurringRunsAsync([.. requeueable.Select(x => x.Id)]);
        result.Skipped += refused.Count;
        requeueable = requeueable.FindAll(x => !refused.Contains(x.Id));

        // Step 1: UPDATE all child rows first. ExecuteUpdateAsync acquires statement-level
        // row locks held until commit, matching the child-then-parent lock order used by
        // single RequeueJob (line 107 → 139). This is the must-fix for the deadlock that
        // would otherwise occur when a concurrent single RequeueJob races us for the same
        // (child, parent) pair.
        var perParentAffected = new Dictionary<Guid, int>();

        // Parentless requeues — HandlerType always cleared (matches single-job RequeueJob).
        var parentless = requeueable.Where(x => x.ParentJobId == null).ToList();
        foreach (var group in parentless.GroupBy(x => x.CurrentState))
        {
            var sourceState = group.Key;

            // Sort ids — gives concurrent bulk callers identical UPDATE statements.
            var ids = group.Select(x => x.Id).Order().ToArray();

            var affected = await ExecuteRequeueUpdate(ids, sourceState, now, clearHandler: true);
            ApplyRequeueAccounting(result, affected, ids.Length);
            await AddRequeueLogsForFlipped(ids, now, flippedForMeter);
            CollectQueues(ids, queueById, affected, queues);
        }

        // Parented children — clearHandler decided from pre-fetched parent kind (no lock).
        // Parent missing from the kind dict ⇒ treat as no-parent ⇒ clearHandler = true
        // (matches single RequeueJob's behavior when LockJobByIdWaitAsync returns null).
        // Sort by parent id so concurrent BulkRequeueJobs callers acquire parent locks in
        // identical order — eliminates the cross-caller cycle on Phase 2 parent locks.
        var byParent = requeueable
            .Where(x => x.ParentJobId != null)
            .GroupBy(x => x.ParentJobId!.Value)
            .OrderBy(g => g.Key)
            .ToList();

        foreach (var pg in byParent)
        {
            var parentId = pg.Key;
            var clearHandler = !parentKinds.TryGetValue(parentId, out var parentKind)
                || parentKind != JobKind.Message;
            var totalAffected = 0;

            foreach (var group in pg.GroupBy(x => x.CurrentState))
            {
                var sourceState = group.Key;
                var ids = group.Select(x => x.Id).Order().ToArray();

                var affected = await ExecuteRequeueUpdate(ids, sourceState, now, clearHandler);
                totalAffected += affected;

                ApplyRequeueAccounting(result, affected, ids.Length);
                await AddRequeueLogsForFlipped(ids, now, flippedForMeter);
                CollectQueues(ids, queueById, affected, queues);
            }

            if (totalAffected > 0)
            {
                perParentAffected[parentId] = totalAffected;
            }
        }

        await ClearRecoveryStampsAsync([.. requeueable.Select(x => x.Id)], now);

        // Step 2: lock the parents, in id order in one statement as the children, and bump JobCount. Set-based: the
        // values come from the rows under the lock, never from a parent an earlier chunk or the application tracks.
        if (perParentAffected.Count > 0)
        {
            await _sqlQueries.LockJobsByIdWaitAsync(_context, [.. perParentAffected.Keys.Order()], default);

            var groups = perParentAffected.GroupBy(
                x => (Requeued: x.Value, IsBatch: parentKinds.GetValueOrDefault(x.Key) == JobKind.Batch),
                x => x.Key);
            foreach (var group in groups)
            {
                await ReopenParentsAsync([.. group.Order()], group.Key.Requeued, group.Key.IsBatch ? State.Awaiting : State.Processing);
            }
        }

        await _context.SaveChangesAsync();
        await transaction.CommitAsync();

        return (result, queues, flippedForMeter, refused);
    }

    // Each parent waits for that many more children, and a message or batch that had ended runs again, as in
    // RequeueJob. A job a continuation hangs off stays as it ended: nothing ends a reopened job again.
    private Task<int> ReopenParentsAsync(Guid[] parentIds, int requeued, State reopened) =>
        _context.Set<Job>()
            .Where(x => parentIds.Contains(x.Id))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.JobCount, j => j.JobCount + requeued)
                .SetProperty(j => j.ExpireAt, j => j.Kind != JobKind.Job && (j.CurrentState == State.Completed || j.CurrentState == State.Failed) ? null : j.ExpireAt)
                .SetProperty(j => j.CurrentState, j => j.Kind != JobKind.Job && (j.CurrentState == State.Completed || j.CurrentState == State.Failed) ? reopened : j.CurrentState));

    // A requeued run of a recurring job starts a run of its definition, so it keeps rule 8.9's one run alive at a time
    // as the scheduler and the trigger do: refused while another run of the definition is alive, and the definition's
    // Version claimed in this save (read before the check), so of two starts that both read "nothing alive" the later
    // save fails. A job that is no run pays one read through the JobLog (JobId, EventType, Timestamp) index.
    private async Task ClaimRecurringRunAsync(Guid jobId)
    {
        var refused = await ClaimRecurringRunsAsync([jobId]);

        if (refused.Count > 0)
        {
            throw new RecurringJobRunInProgressException();
        }
    }

    // The bulk form: the jobs refused. Of several runs of one definition in these jobs, one is requeued and the rest are
    // refused (a run that is itself alive, Scheduled, is the one kept), so two are never alive at once. A run is known by
    // its Created log row, also when the cleanup trimmed its history row; a requeued run without one gets a history row
    // again in this save, since the scheduler and the trigger see a run alive only through it.
    private async Task<HashSet<Guid>> ClaimRecurringRunsAsync(Guid[] jobIds)
    {
        var runsOf = await RecurringJobRuns.DefinitionsOfAsync(_context, jobIds, default);

        if (runsOf.Count == 0)
        {
            return [];
        }

        var definitionIds = runsOf.Values
            .Select(x => x.RecurringJobId)
            .Distinct()
            .ToArray();
        var definitions = await _context.Set<RecurringJob>()
            .Where(x => EF.Parameter(definitionIds).Contains(x.Id))
            .ToListAsync();
        var aliveRuns = (await RecurringJobRuns.AliveRunsAsync(_context, definitionIds, default))
            .GroupBy(x => x.RecurringJobId)
            .ToDictionary(x => x.Key, x => x.Select(y => y.JobId).ToHashSet());
        var existing = definitions
            .Select(x => x.Id)
            .ToHashSet();
        var refused = new HashSet<Guid>();
        var started = new HashSet<int>();
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // A run of a deleted definition is requeued as any job: nothing is left to keep one run of.
        foreach (var jobId in runsOf.Keys
            .Where(x => existing.Contains(runsOf[x].RecurringJobId))
            .Order())
        {
            var runOf = runsOf[jobId];

            if (!aliveRuns.TryGetValue(runOf.RecurringJobId, out var alive))
            {
                alive = [];
                aliveRuns[runOf.RecurringJobId] = alive;
            }

            if (alive.Any(x => x != jobId))
            {
                refused.Add(jobId);

                continue;
            }

            alive.Add(jobId);
            started.Add(runOf.RecurringJobId);

            if (!runOf.HasHistoryRow)
            {
                _context.Set<RecurringJobLog>().Add(new RecurringJobLog
                {
                    RecurringJobId = runOf.RecurringJobId,
                    JobId = jobId,
                    CreatedAt = now,
                });
            }
        }

        foreach (var definition in definitions.Where(x => started.Contains(x.Id)))
        {
            definition.Version = Guid.NewGuid();
        }

        return refused;
    }

    // A command reads every job it changes under its own lock: a job an earlier command in the scope left tracked would
    // come back from the locking query with the values it had then, and a parent's JobCount another caller raised since
    // would be written over.
    private void StartCommand() => _context.ChangeTracker.Clear();

    private async Task<int> ExecuteRequeueUpdate(Guid[] ids, State sourceState, DateTime now, bool clearHandler)
    {
        // Conditional UPDATE: only flips rows still in sourceState. Concurrent DeleteJob holds
        // the row lock from LockJobByIdWaitAsync; this UPDATE blocks, then sees the post-Delete
        // state and excludes the row. Tie-breaker semantic — whichever writer commits first
        // wins, exactly one of {Delete, Requeue} ever wins per row.
        // The caller has already locked every row of the chunk in id order.
        if (clearHandler)
        {
            return await _context.Set<Job>()
                .Where(x => ids.Contains(x.Id))
                .Where(x => x.CurrentState == sourceState)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.CurrentState, State.Enqueued)
                    .SetProperty(j => j.ScheduleTime, now)
                    .SetProperty(j => j.ExpireAt, (DateTime?)null)
                    .SetProperty(j => j.HandlerType, (string?)null));
        }

        return await _context.Set<Job>()
            .Where(x => ids.Contains(x.Id))
            .Where(x => x.CurrentState == sourceState)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.CurrentState, State.Enqueued)
                .SetProperty(j => j.ScheduleTime, now)
                .SetProperty(j => j.ExpireAt, (DateTime?)null));
    }

    // An operator's requeue starts the job afresh, so a crash recovery's wait for an earlier run's slot is dropped (#585).
    // Recovery stamps every job it requeues, and a job with no concurrency key keeps the stamp, so a chunk can hold many:
    // one read of the flipped rows that carry it, then each row's cleared metadata rides the chunk's one save, which EF
    // batches. The rows are under the chunk's locks, and each stub carries the RunId and CancellationMode read under
    // them, the concurrency tokens of a tracked job update on Warp's own context (§2.14). The chunk's retry starts from
    // an empty change tracker (StartCommand), so a retried chunk attaches them again.
    private async Task ClearRecoveryStampsAsync(Guid[] ids, DateTime now)
    {
        var stamped = await _context.Set<Job>()
            .AsNoTracking()
            .Where(x => ids.Contains(x.Id))
            .Where(x => x.CurrentState == State.Enqueued)
            .Where(x => x.ScheduleTime == now)
            .Where(x => x.Metadata != null)
            .Where(x => x.Metadata!.Contains(RecoveryStamp.RecoveredAtKey))
            .Select(x =>
                new
                {
                    x.Id,
                    x.Metadata,
                    x.RunId,
                    x.CancellationMode,
                })
            .ToListAsync();

        foreach (var row in stamped)
        {
            var cleared = RecoveryStamp.ClearedOrNull(row.Metadata, out var changed);
            if (!changed)
            {
                continue;
            }

            var stub = new Job
            {
                Id = row.Id,
                Metadata = row.Metadata,
                RunId = row.RunId,
                CancellationMode = row.CancellationMode,
            };
            _context.Set<Job>().Attach(stub);
            stub.Metadata = cleared;
        }
    }

    // Requeueing no longer rewrites the source state's counter. Those counters record that a job DID
    // succeed / fail / get deleted; a later requeue does not un-happen it. "How many are failed right now"
    // is answered by querying Job (which is what the dashboard tile already does), so the decrement only
    // made the counter a worse copy of a query while breaking three things: the lifetime key stopped
    // agreeing with the sum of its own hourly buckets (the decrement wrote no bucket row), the dashboard's
    // rate chart could see a negative delta, and a reason breakdown could never be reconciled with a total
    // that gets rewritten.
    private static void ApplyRequeueAccounting(BulkResultModel result, int affected, int groupSize)
    {
        if (affected == 0)
        {
            result.Skipped += groupSize;

            return;
        }

        result.Succeeded += affected;
        result.Skipped += groupSize - affected;
    }

    private async Task AddRequeueLogsForFlipped(Guid[] ids, DateTime now, List<(string? Type, string Queue)> flippedForMeter)
    {
        // Re-query inside the transaction to identify rows our UPDATE just flipped. ScheduleTime
        // = now narrows the result to our batch — collisions only matter if two BulkRequeueJobs
        // calls land on the same tick, in which case both add identical Requeued log entries.
        var flipped = await _context.Set<Job>()
            .AsNoTracking()
            .Where(x => ids.Contains(x.Id))
            .Where(x => x.CurrentState == State.Enqueued)
            .Where(x => x.ScheduleTime == now)
            .Select(x =>
                new
                {
                    x.Id,
                    x.Type,
                    x.Queue,
                })
            .ToListAsync();

        // Count what we actually flipped, from the same in-transaction re-query that writes the logs.
        // ApplyRequeueAccounting's `affected` comes from a different statement and can diverge, so deriving
        // the counter from it would break the one-counter-per-Requeued-log invariant.
        AddRequeueCounters(OutcomeReason.Manual, flipped.Count);

        foreach (var job in flipped)
        {
            // Buffered for the caller to emit AFTER the chunk's commit — the meter mirrors the counter
            // one-to-one, but must never record a requeue a rollback then undoes.
            flippedForMeter.Add((job.Type, WarpQueues.OrDefault(job.Queue)));

            _context.Set<JobLog>().Add(new JobLog
            {
                JobId = job.Id,
                EventType = JobLogEventTypes.Requeued,
                Timestamp = now,
                Level = "Information",
                Message = $"Job {job.Id} was requeued",
            });
        }
    }

    /// <summary>
    /// Writes the requeue state total and its reason breakdown, each with an hourly bucket row.
    /// </summary>
    /// <remarks>
    /// The bucket is stamped here, at the write site, because <c>Counter</c> is <c>Id</c>/<c>Key</c>/<c>Value</c>
    /// with no timestamp — <c>CounterAggregator</c> folds rows whenever it next runs and cannot know when the
    /// event actually happened, so deriving the hour at fold time would misattribute any row that outlived a
    /// tick. All four are append-only: a requeue that later succeeds does not un-count anything.
    /// </remarks>
    private void AddRequeueCounters(OutcomeReason reason, int count)
    {
        AddStatCounters(OutcomeStatKeys.Requeued, count);
        AddStatCounters(OutcomeStatKeys.Reason(OutcomeStatKeys.RequeuedToken, reason), count);
    }

    /// <summary>
    /// Writes a <c>stats:</c> lifetime row and its hourly bucket sibling. Never one without the other — a
    /// lifetime row with no bucket makes the lifetime total disagree with the sum of its own buckets, which
    /// is exactly what the Counters chart plots against.
    /// </summary>
    private void AddStatCounters(string key, int count)
    {
        if (count <= 0)
        {
            return;
        }

        var hourSuffix = OutcomeStatKeys.HourSuffix(_timeProvider.GetUtcNow().UtcDateTime);

        _context.Set<Counter>().Add(new Counter { Key = key, Value = count });
        _context.Set<Counter>().Add(new Counter { Key = OutcomeStatKeys.Hourly(key, hourSuffix), Value = count });
    }

    private static void CollectQueues(Guid[] ids, Dictionary<Guid, string> queueById, int affected, HashSet<string> queues)
    {
        if (affected == 0)
        {
            return;
        }

        // Worst case: queues includes a queue where every row lost the race. The notification
        // is then a harmless wake-up — workers fetch, find nothing, go back to sleep.
        foreach (var id in ids)
        {
            if (queueById.TryGetValue(id, out var queue))
            {
                queues.Add(queue);
            }
        }
    }

    public async Task<BulkResultModel> DeleteFailedJobsByType(string type)
    {
        var result = new BulkResultModel();
        while (true)
        {
            var ids = await _context.Set<Job>()
                .Where(x => x.Kind == JobKind.Job && x.CurrentState == State.Failed && x.Type == type)
                .Select(x => x.Id)
                .Take(1000)
                .ToListAsync();

            if (ids.Count == 0)
            {
                break;
            }

            var batchResult = await BulkDeleteJobs([.. ids]);
            result.Succeeded += batchResult.Succeeded;
            result.Skipped += batchResult.Skipped;
        }

        return result;
    }

    public async Task<BulkResultModel> RequeueFailedJobsByType(string type)
    {
        var result = new BulkResultModel();

        // A refused recurring run stays Failed: later rounds leave it out, or the loop would pick it forever.
        var refused = new HashSet<Guid>();
        while (true)
        {
            var passedOver = refused.ToArray();

            // Oldest first: each round stamps a later ScheduleTime than the one before it, and the
            // worker claim orders by ScheduleTime, so paging oldest-first runs the oldest failures first.
            // Within a round every row shares one ScheduleTime, so pickup order inside it is not guaranteed.
            var ids = await _context.Set<Job>()
                .Where(x => x.Kind == JobKind.Job && x.CurrentState == State.Failed && x.Type == type)
                .Where(x => !EF.Parameter(passedOver).Contains(x.Id))
                .OrderBy(x => x.CreateTime)
                .ThenBy(x => x.Id)
                .Select(x => x.Id)
                .Take(1000)
                .ToListAsync();

            if (ids.Count == 0)
            {
                break;
            }

            var batchResult = await BulkRequeueAsync([.. ids], refused);
            result.Succeeded += batchResult.Succeeded;
            result.Skipped += batchResult.Skipped;
        }

        return result;
    }

    // A running message or batch is the Orchestrator's to end, from its children: the bulk delete leaves it as it is
    // (see DeleteJob).
    private static bool IsRunningParent(State state, JobKind kind) => state == State.Processing && kind != JobKind.Job;

    // How many of the ids a bulk call was given these are, duplicates included.
    private static int TimesPassed(Dictionary<Guid, int> passed, IEnumerable<Guid> ids) => ids.Sum(x => passed[x]);

    private sealed record RequeueCandidate(Guid Id, State CurrentState, Guid? ParentJobId, string? Queue);
}
