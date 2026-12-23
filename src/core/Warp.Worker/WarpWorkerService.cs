using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Events;
using Warp.Core.Handlers;
using Warp.Core.Logging;
using Warp.Core.Notifications;
using Warp.Core.Observability;
using Warp.Core.Services;
using Warp.Worker.Logging;
using Warp.Worker.Services;

namespace Warp.Worker;

internal interface IWarpWorkerService
{
    Task<bool> GetAndProcessJob(CancellationToken cancellationToken);
}

internal sealed class WarpWorkerService<TContext> : IWarpWorkerService
    where TContext : DbContext
{
    private readonly Guid _workerId;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ILogger<WarpWorkerService<TContext>> _logger;
    private readonly WarpServerConfiguration _configuration;
    private readonly WorkerGroupConfiguration _groupConfiguration;
    private readonly TimeProvider _timeProvider;
    private readonly IWarpNotificationTransport _notificationTransport;
    private readonly IWarpSqlQueries<TContext> _sqlQueries;
    private readonly ServerTaskSignals<TContext> _signals;
    private readonly WarpCounterBuffer _counterBuffer;

    // Increments staged for the unit of work in flight. Pushed to the shared buffer only once that work
    // COMMITS, so a rollback drops them exactly as the old row-per-increment writes did. Safe as instance
    // state: one WarpWorkerService belongs to one worker and processes one job at a time.
    private readonly List<(string Key, int Value)> _stagedCounters = [];

    // The job's per-type / per-handler statistics, staged with _stagedCounters and discarded with them
    // (ClearStaged); spelled out as keys only once the unit of work commits.
    private JobStatSample? _stagedStats;

    // The meters of the current job's ending, recorded once the job's run is over (RecordStagedMeters), not by each
    // finalizing attempt: a write tried again after a transient failure, or a failed write the failure arm ends
    // again, would otherwise record one handler run two or more times. A later attempt replaces the earlier one's.
    private JobMeters? _stagedMeters;

    // The terminal log rows the current job's latest finalizing attempt added to the worker context, and
    // whether such an attempt was made. Both exist for two rare cases: a finalizing write retried after a transient
    // failure (WriteFinalizationAsync), and one that failed otherwise after the handler ran, where the failure arm
    // finalizes the SAME tracked job again (see BeginFinalizingTransactionAsync).
    private readonly List<JobLog> _finalizationLogs = [];

    // The diagnostic rows the current job's finalizing attempts added (the deferred "Processing" row, the
    // handler's log lines, progress rows): unlike the terminal rows they belong to every attempt, so a
    // re-finalization writes them again when the abandoned attempt's COMMIT failed after its save.
    private readonly List<JobLog> _diagnosticLogs = [];
    private readonly DeferredJobLog _processingLog = new();
    private readonly RunningJobMonitor _monitor;
    private bool _finalizationAttempted;

    // The run id the claim stamped on the current job (#347): what a re-finalization's guard compares with.
    private Guid? _claimedRunId;

    private readonly EnqueueAnnouncements? _announcements;
    private readonly IDatabaseExceptionClassifier _exceptionClassifier;

    public WarpWorkerService(Guid workerId, IServiceScopeFactory serviceScopeFactory, ILogger<WarpWorkerService<TContext>> logger, IOptions<WarpServerConfiguration> configuration, WorkerGroupConfiguration groupConfiguration, TimeProvider timeProvider, IWarpSqlQueries<TContext> sqlQueries, IWarpNotificationTransport notificationTransport, ServerTaskSignals<TContext> signals, WarpCounterBuffer counterBuffer)
        : this(workerId, serviceScopeFactory, logger, configuration, groupConfiguration, timeProvider, sqlQueries, notificationTransport, signals, counterBuffer, monitor: null)
    {
    }

    // The host passes the worker group's monitor (rule 6.14); built on its own, a worker watches its jobs alone.
    internal WarpWorkerService(Guid workerId, IServiceScopeFactory serviceScopeFactory, ILogger<WarpWorkerService<TContext>> logger, IOptions<WarpServerConfiguration> configuration, WorkerGroupConfiguration groupConfiguration, TimeProvider timeProvider, IWarpSqlQueries<TContext> sqlQueries, IWarpNotificationTransport notificationTransport, ServerTaskSignals<TContext> signals, WarpCounterBuffer counterBuffer, RunningJobMonitor? monitor)
    {
        _monitor = monitor ?? new RunningJobMonitor(serviceScopeFactory, timeProvider, configuration.Value, sqlQueries.RenewRunningJobsAndReportAsync, logger);
        _workerId = workerId;
        _serviceScopeFactory = serviceScopeFactory;
        _logger = logger;
        _configuration = configuration.Value;
        _groupConfiguration = groupConfiguration;
        _timeProvider = timeProvider;
        _sqlQueries = sqlQueries;
        _notificationTransport = notificationTransport;
        _signals = signals;

        _counterBuffer = counterBuffer;

        // Resolved here and not when first needed: a handler that outlived its host finishes after the service
        // provider is disposed (#446). Not a parameter: the type is internal to Core, the constructor is public.
        using var scope = serviceScopeFactory.CreateScope();
        _announcements = scope.ServiceProvider.GetService<EnqueueAnnouncements>();

        // What makes a failed finalizing write worth trying again (FinalizingWriteRetry). None registered (a worker
        // built on its own): no deadlock is recognised, a failure the provider calls transient still is.
        _exceptionClassifier = scope.ServiceProvider.GetService<IDatabaseExceptionClassifier>() ?? UnclassifiedDatabaseErrors.Instance;
    }

    public async Task<bool> GetAndProcessJob(CancellationToken cancellationToken)
    {
        // Anything still staged belongs to a previous job whose unit of work never committed; drop it.
        ClearStaged();
        _stagedMeters = null;

        // Worker scope — owns Warp state (Job, JobLog, Counter). Isolated from handler's DbContext.
        using var workerScope = _serviceScopeFactory.CreateScope();
        var workerContext = workerScope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // Atomic claim: UPDATE ... RETURNING (PG) / UPDATE ... OUTPUT (MSSQL) with
        // FOR UPDATE SKIP LOCKED / ROWLOCK+UPDLOCK+READPAST baked into the SQL. No SELECT→UPDATE
        // window, no dependency on a regex-rewriting interceptor. Concurrent workers across
        // servers get distinct rows or nothing at all — never the same row.
        // A stop ends the claim only where nothing it committed is lost (the provider's contract, rule 6.9): a job it
        // returns as the host stops runs, as one claimed a moment earlier does.
        var claimed = await _sqlQueries.ClaimEnqueuedJobsAsync(
            workerContext,
            _groupConfiguration.Queues,
            _workerId,
            now,
            limit: 1,
            watermark: null,
            cancellationToken);

        if (claimed.Count == 0)
        {
            return false;
        }

        var job = claimed[0];
        _claimedRunId = job.RunId;

        WorkerLog.FetchedJob(_logger, _workerId, job.Id);

        // OTel "receive" span — covers post-fetch / pre-handler bookkeeping (the Processing
        // log row + commit). Closes before the consumer span opens, so receive and process
        // are siblings under the caller's trace, not nested.
        using (var receiveSpan = WarpTelemetry.StartReceiveActivity(job.Queue))
        {
            receiveSpan?.SetTag(WarpTelemetryAttributes.MessagingMessageId, job.Id.ToString());
            receiveSpan?.SetTag(WarpTelemetryAttributes.WarpWorkerId, _workerId.ToString());

            // The claim itself is committed atomically via UPDATE RETURNING. The "Processing" log row is
            // not written here on its own, which cost every job a statement and a commit before its
            // handler started: it goes with the monitor's first flush or the finalizing write (rule 6.12).
            _processingLog.Set(JobAttempt.ProcessingLog(job.Id, _workerId, now));

            // Queue-wait SLI (§8.26): staged and summed into the process counter buffer — no rows on this
            // SaveChanges and no extra round-trip (§0.2/§6.1).
            // Indexed: a foreach over the interface would allocate its enumerator for every job.
            var queueWait = JobAttempt.QueueWait(job, now, _configuration);
            for (var i = 0; i < queueWait.Count; i++)
            {
                EmitCounter(queueWait[i].Key, queueWait[i].Value);
            }

            // The claim is committed, so the queue-wait increments staged above are real.
            CommitStagedCounters();
        }

        // A new job: nothing of the previous job's finalization applies to it.
        _finalizationAttempted = false;
        _finalizationLogs.Clear();
        _diagnosticLogs.Clear();

        var logCollector = new JobLogCollector { JobId = job.Id, TimeProvider = _timeProvider, WorkerId = _workerId };
        var progressCollector = new JobProgressCollector { JobId = job.Id, TimeProvider = _timeProvider, WorkerId = _workerId };
        using var jobCts = new CancellationTokenSource();
        using var monitoring = _monitor.Register(JobRunOwner.Of(job, _workerId), logCollector, progressCollector, _processingLog, jobCts, cancellationToken);

        var jobTypeName = WarpTelemetry.GetShortTypeName(job.Type);
        var activity = JobAttempt.StartActivity(job, _workerId, jobTypeName);

        // Note: the worker-fetch SQL filters Kind = JobKind.Job (see PostgresWarpSqlQueries.cs /
        // SqlServerWarpSqlQueries.cs). Batch / Message jobs never reach this code path —
        // messaging.batch.message_count is set on the producer span in BatchPublisher and on the
        // batch's orchestration log, not here.
        WarpTelemetry.JobsActive.Add(1, new KeyValuePair<string, object?>("queue", job.Queue));
        Stopwatch? handlerStopwatch = null;
        IServiceScope? handlerScope = null;

        // NotWritten when the finalizing write found the row no longer this run's (#347): nothing to announce.
        var written = FinalizingWrite.NotWritten;
        JobContext? jobContext = null;
        JobExecutionInfo? execution = null;
        DateTime? totalDeadlineUtc = null;
        var incomingAttempts = 0L;

        // Set once the handler has returned: from then on an exception is the worker's own (its finalizing
        // write), never part of a cancellation, even when the job's token was cancelled meanwhile.
        var handlerReturned = false;
        try
        {
            WorkerLog.ExecutingJob(_logger, _workerId, job.Id);

            if (_configuration.EnableHandlerLogging)
            {
                JobLogContext.Current = logCollector;
            }

            execution = new JobExecutionInfo
            {
                JobId = job.Id,
                TraceId = job.TraceId ?? job.Id,
            };
            JobExecutionContext.Current = execution;

            // Handler scope — isolated DbContext for handler + pipeline behaviors.
            // Handler's change tracker is disposed with this scope, never leaking into worker saves.
            handlerScope = _serviceScopeFactory.CreateScope();

            jobContext = JobAttempt.CreateContext(handlerScope.ServiceProvider, job, progressCollector);
            (totalDeadlineUtc, incomingAttempts) = JobAttempt.ReadAttempt(jobContext, activity);

            handlerStopwatch = Stopwatch.StartNew();
            await JobAttempt.ExecuteAsync(job, handlerScope.ServiceProvider, jobCts.Token);
            handlerStopwatch.Stop();
            handlerReturned = true;

            // The handler owns its DbContext and commits its own work (rule 6.17): the worker never
            // resolves or saves it.

            // Read metadata and outcome from handler scope before disposing
            JobSpanTags.SetMaxAttempts(activity, jobContext.Metadata);
            job.Metadata = JsonSerializer.Serialize(jobContext.Metadata);
            var successOutcome = jobContext.Outcome;
            jobContext.ProgressCollector = null;
            handlerScope.Dispose();
            handlerScope = null;

            // Best effort (#576): a takeover the monitor has marked by now, also during the scope's cleanup (the job
            // is still watched, so renewed), ends the attempt with no write. One marked after this read ends as any
            // write of a run no longer holding its row: refused by the run id.
            if (monitoring.TakenOver)
            {
                EndTakenOver(monitoring, activity);

                return true;
            }

            var durationMs = handlerStopwatch.Elapsed.TotalMilliseconds;
            JobAttempt.RecordSucceeded(activity, job, jobTypeName, successOutcome, durationMs);

            JobLogContext.Current = null;
            JobExecutionContext.Current = null;

            WorkerLog.CompletedJob(_logger, _workerId, job.Id);

            monitoring.Dispose();

            // As the attempt leaves them, before its outcome plans a next one (PendingCancellation).
            var ifCancelled = successOutcome != null && PendingCancellation.CanBeOverridden(successOutcome.State)
                ? new PendingCancellation(job.ScheduleTime, job.HandlerType, incomingAttempts, durationMs, _workerId, _configuration.JobExpirationTimeout)
                : null;
            JobAttempt.ApplyOutcome(job, successOutcome, State.Completed);

            // A transient failure of this write is retried, and one that outlasts the retries leaves the job
            // Processing for StaleJobRecovery: it never reaches the failure arm below, which would end a handler
            // that returned as Failed (#547). Any other failure of the write still does.
            var finalDurationMs = handlerStopwatch.Elapsed.TotalMilliseconds;
            written = await WriteFinalizationAsync(workerContext, job, Bound(monitoring, cancellationToken), async () =>
            {
                FinalizeJobState(workerContext, job, null, finalDurationMs, successOutcome, totalDeadlineUtc, incomingAttempts);
                if (_configuration.EnableHandlerLogging)
                {
                    await SaveJobLogs(workerContext, logCollector);
                }

                await SaveProgressRows(workerContext, progressCollector);

                return ifCancelled;
            });
        }
        catch (Exception) when (monitoring.TakenOver)
        {
            // Whatever threw, the handler or its scope's cleanup, and whatever the host token says: the job is another run's
            // (#576). Best effort, read as the flag is now: a takeover marked after this read ends as a write refused by
            // the run id.
            EndTakenOver(monitoring, activity);

            return true;
        }
        catch (ObjectDisposedException) when (NeverRunDecision.HandsBack(handlerReturned, cancellationToken.IsCancellationRequested, execution, jobContext?.Outcome))
        {
            // The host stopped and disposed its services while a behaviour before the handler still needed them
            // (#446): the handler never ran, so this is not a failure. The job is handed back to the queue, as the
            // dispatcher hands back a job it could not start (NeverStartedHandBack, lockstep, rule 8.33). Should that
            // write fail too, the row stays Processing for stale job recovery.
            // Not when a behaviour had already decided the job before an outer one threw (a skip, a rate limit's slot, a
            // mutex's requeue): the failure arm writes that, as on a running host. Retry's answer to this exception is no such decision.
            _logger.LogInformation("Not running job {id}: the host has stopped; it goes back to the queue", job.Id);
            monitoring.Dispose();
            written = await HandBackAsync(workerContext, job, logCollector, progressCollector) ? FinalizingWrite.Written : FinalizingWrite.NotWritten;
        }
        catch (Exception e) when (!handlerReturned && jobCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Decided by the token, not by the exception's type (#477): only the monitor cancels the job's
            // token, and only for a user's cancel or delete (the host stopping does not), so whatever the
            // handler threw once it was cancelled is part of the cancellation. Handlers and the libraries under
            // them wrap the OperationCanceledException, or report the cancel as an error of their own. Only
            // while the handler runs: a failed finalizing write after it returned goes to the arm below, with
            // its exception in the job's log, as it did before.
            JobAttempt.MarkHandlerFailed();

            // Job was cancelled or deleted while running — dispose handler scope first
            handlerScope?.Dispose();
            handlerScope = null;

            handlerStopwatch?.Stop();
            JobAttempt.RecordCancelled(activity, job, jobTypeName);
            JobLogContext.Current = null;
            JobExecutionContext.Current = null;
            _logger.LogInformation("Job {id} was cancelled", job.Id);
            if (e is not OperationCanceledException)
            {
                _logger.LogDebug(e, "Job {id} threw {exceptionType} after its cancellation was requested; treated as cancelled", job.Id, e.GetType().Name);
            }

            // Read before letting go of the registration: Cancel fails the job, Delete deletes it (§8.5).
            var requested = monitoring.RequestedCancellation;
            monitoring.Dispose();

            var cancelNow = _timeProvider.GetUtcNow().UtcDateTime;
            var cancelDurationMs = handlerStopwatch?.Elapsed.TotalMilliseconds;
            var cancelled = CancelledFinalization.Build(requested, job.Id, _workerId, cancelNow, _configuration.JobExpirationTimeout, cancelDurationMs);

            // A delete that replaced the cancel after the monitor had read it ends the job Deleted all the same.
            var ifReplaced = new PendingCancellation(job.ScheduleTime, job.HandlerType, incomingAttempts, cancelDurationMs, _workerId, _configuration.JobExpirationTimeout)
            {
                Replaces = cancelled.Log,
            };
            job.CurrentState = cancelled.State;
            job.ExpireAt = cancelled.ExpireAt;

            // Same as the success and failure arms: the policy stamped for this attempt (§8.8) lives only
            // in the handler-scope context until a finalizing write persists it. Dropping it here would
            // make a cancelled-then-requeued job re-resolve — the one path that broke stamp-once.
            if (jobContext != null)
            {
                job.Metadata = JsonSerializer.Serialize(jobContext.Metadata);
            }

            written = await WriteFinalizationAsync(workerContext, job, Bound(monitoring, cancellationToken), async () =>
            {
                ClearCancellationMode(workerContext, job);

                // The monitor read the mark off the row, so this write expects it there.
                CancellationModeOf(workerContext, job).OriginalValue = requested;
                job.CurrentWorkerId = null;
                job.LastKeepAlive = null;
                job.RunId = null;

                // Match FinalizeJobState (and the dispatcher's cancel arm): emit the hourly bucket alongside the
                // lifetime row, or a cancellation is invisible on the Counters chart and the lifetime total stops
                // reconciling with the sum of its own buckets. The keys and the final log row come from
                // CancelledFinalization, shared with the dispatcher's cancel arm (§8.33 lockstep).
                foreach (var key in cancelled.CounterKeys)
                {
                    EmitCounter(key, 1);
                }

                workerContext.Set<JobLog>().Add(cancelled.Log);
                _finalizationLogs.Add(cancelled.Log);
                if (_configuration.EnableHandlerLogging)
                {
                    await SaveJobLogs(workerContext, logCollector);
                }

                await SaveProgressRows(workerContext, progressCollector);

                return ifReplaced;
            });
        }
        catch (Exception e)
        {
            JobAttempt.MarkHandlerFailed();
            handlerStopwatch?.Stop();
            var errorDurationMs = handlerStopwatch?.Elapsed.TotalMilliseconds;

            // Read pipeline outcome from handler scope before disposing
            var outcome = jobContext?.Outcome;
            var ifCancelled = PendingCancellation.CanBeOverridden(outcome?.State ?? State.Failed)
                ? new PendingCancellation(job.ScheduleTime, job.HandlerType, incomingAttempts, errorDurationMs, _workerId, _configuration.JobExpirationTimeout)
                : null;
            JobAttempt.ApplyOutcome(job, outcome, State.Failed);

            // Outside the outcome branch: a throwing handler sets no outcome, and losing the policy stamped
            // for this attempt (§8.8) would let the next one re-resolve to something else.
            if (jobContext != null)
            {
                JobSpanTags.SetMaxAttempts(activity, jobContext.Metadata);
                job.Metadata = JsonSerializer.Serialize(jobContext.Metadata);
            }

            handlerScope?.Dispose();
            handlerScope = null;

            JobAttempt.RecordFailed(activity, job, jobTypeName, e, errorDurationMs);
            JobLogContext.Current = null;
            JobExecutionContext.Current = null;
            WorkerLog.AttemptFailed(_logger, job.Id, e.GetType().Name, e.Message);
            monitoring.Dispose();

            written = await WriteFinalizationAsync(workerContext, job, Bound(monitoring, cancellationToken), async () =>
            {
                FinalizeJobState(workerContext, job, e, errorDurationMs, outcome, totalDeadlineUtc, incomingAttempts);
                if (_configuration.EnableHandlerLogging)
                {
                    await SaveJobLogs(workerContext, logCollector);
                }

                await SaveProgressRows(workerContext, progressCollector);

                return ifCancelled;
            });
        }
        finally
        {
            // A scoped service whose Dispose throws must not skip the bookkeeping below: the exception still leaves
            // this method as before, after it.
            try
            {
                handlerScope?.Dispose();
            }
            finally
            {
                RecordStagedMeters();
                WarpTelemetry.JobsActive.Add(-1, new KeyValuePair<string, object?>("queue", job.Queue));
                activity?.Stop();
                activity?.Dispose();
                JobLogContext.Current = null;
                JobExecutionContext.Current = null;
            }
        }

        // A refusal on a RETRY still announces: the earlier attempt's COMMIT may have reached the database with its
        // reply lost, so the ending may be stored (the dispatcher wakes for every job it flushes, rule 8.33). A wake
        // with nothing to do costs one Orchestrator pass; nothing is counted for it.
        if (written == FinalizingWrite.NotWritten)
        {
            return true;
        }

        // SignalJobFinalized fires the in-process signal; the transport publish covers
        // cross-process subscribers (other servers' Orchestrator instances, dashboard hub).
        // DispatchAsync would double-fire the local signal — handled here separately.
        // Both carry the job's parent, so the Orchestrator checks that one parent and not every parent
        // in flight, and the job itself once it is at rest, since a continuation may wait on it (rule
        // 6.11). Both ids are on the claimed row: no query, no extra statement.
        // A refused retry names the job whatever its in-memory ending: the retry staged the attempt's own ending again,
        // while the lost COMMIT may have stored another (a pending cancel or delete applied). The Orchestrator decides
        // from the stored state, so a job that is in fact not at rest is harmless to name.
        Guid? settled = written == FinalizingWrite.RefusedOnRetry || job.CurrentState is State.Completed or State.Failed or State.Deleted ? job.Id : null;
        _signals.SignalJobFinalized(job.ParentJobId, settled);

        // With push on, the cross-process half goes through the relay, which merges a batch of these into
        // one notification: published here, it was one round trip per job on this path, and on SQL Server
        // a fan-out to every listening process per job (~2 statements per job more than one per batch).
        var finalized = new Notification(NotificationKind.JobFinalized, FinalizedParentsPayload.Encode(job.ParentJobId, settled));
        if (_announcements is { IsActive: true })
        {
            _announcements.Announce([finalized]);
        }
        else
        {
            // No relay, or it stopped with the host before this handler returned (#446). Not the stopping token:
            // it has fired by then, and the job is already committed.
            await NotificationDispatch.FireAsync(_notificationTransport, [finalized], CancellationToken.None);
        }

        return true;
    }

    /// <summary>
    /// Writes a finalization: opens the finalizing transaction, lets <paramref name="stage"/> put the attempt's
    /// ending on the context (it returns the attempt's <see cref="PendingCancellation"/>), saves and commits.
    /// NotWritten when nothing was written: the row is no longer this run's, or the write failed for good;
    /// RefusedOnRetry when a retried write was refused, whose earlier attempt may have committed with its reply lost.
    /// <para>
    /// A transient failure of the write (FinalizingWriteRetry: a deadlock, a command timeout, a dropped connection)
    /// is retried as the dispatcher retries its completion flush (rule 8.33 lockstep), the same ending staged again
    /// from the job as the attempt left it. A COMMIT whose reply was lost did reach the row: the retry then finds the
    /// run id gone and is discarded (CommitFinalizationAsync), so the job ends once; that job's counters are not
    /// counted, as in dispatcher mode. Retries go on while the job's lease holds (<paramref name="bound"/>, at least
    /// three, and no longer than FinalizingWriteRetry.StopBudget once the host's stopping token has fired); a
    /// transient failure past that leaves the job Processing for StaleJobRecovery, as the dispatcher leaves a
    /// completion it could not write. Any other failure is thrown.
    /// </para>
    /// </summary>
    private async Task<FinalizingWrite> WriteFinalizationAsync(DbContext workerContext, Job job, (DateTime RetryUntil, CancellationToken Stopping) bound, Func<Task<PendingCancellation?>> stage)
    {
        var ending = AttemptEnding.Of(job, CancellationModeOf(workerContext, job).OriginalValue);
        var attempt = 0;
        FinalizingWriteRetry.StopTime? stopTime = null;
        while (true)
        {
            try
            {
                try
                {
                    await using var transaction = await BeginFinalizingTransactionAsync(workerContext, job);
                    var ifCancelled = await stage();

                    if (await CommitFinalizationAsync(workerContext, transaction, job, ifCancelled))
                    {
                        return FinalizingWrite.Written;
                    }

                    return attempt > 0 ? FinalizingWrite.RefusedOnRetry : FinalizingWrite.NotWritten;
                }
                catch (DbUpdateException ex) when (attempt > 0 && _exceptionClassifier.IsUniqueConstraintViolation(ex))
                {
                    // The earlier attempt's COMMIT may have reached the database with its reply lost: this retry carries
                    // the attempt's diagnostic rows again, and PostgreSQL reports their duplicate key before EF sees that
                    // the run id is gone. Confirmed by the run id (the transaction is rolled back by now); only after a
                    // retry hit a duplicate, so a write that goes through, or fails otherwise, pays nothing for it. Inside
                    // the retried block: a transient failure of this read is retried with the write, within its bound.
                    if (await StoredCancellationModeAsync(workerContext, job) != null)
                    {
                        throw;
                    }

                    DiscardRefused(job);

                    return FinalizingWrite.RefusedOnRetry;
                }
            }
            catch (Exception ex) when (FinalizingWriteRetry.IsTransient(_exceptionClassifier, ex))
            {
                var now = _timeProvider.GetUtcNow().UtcDateTime;
                if (bound.Stopping.IsCancellationRequested)
                {
                    (stopTime ??= new FinalizingWriteRetry.StopTime(_timeProvider)).Mark();
                }

                if (!FinalizingWriteRetry.ShouldRetry(attempt, now, bound.RetryUntil, stopTime?.Elapsed))
                {
                    ClearStaged();
                    _logger.LogError(
                        ex,
                        "Could not write the finalization of job {jobId} after {retries} retries; it stays Processing and StaleJobRecovery takes it over",
                        job.Id,
                        attempt);

                    return FinalizingWrite.NotWritten;
                }

                _logger.LogWarning(
                    ex,
                    "The finalizing write of job {jobId} hit a transient failure (attempt {attempt}); retrying after backoff",
                    job.Id,
                    attempt + 1);

                // Not the stopping token: the job has run, and its ending is written while the host stops too (within
                // FinalizingWriteRetry.StopBudget). On the database clock, as the lease it is bounded by.
                await Task.Delay(FinalizingWriteRetry.Backoff(attempt), _timeProvider, CancellationToken.None);
                ending.Restore(job, CancellationModeOf(workerContext, job));
                attempt++;
            }
        }
    }

    // How long a finalizing write may be retried: read once the watch is disposed, when its last renewal is final.
    private (DateTime RetryUntil, CancellationToken Stopping) Bound(RunningJobMonitor.IWatchedJob monitoring, CancellationToken stoppingToken) =>
        (FinalizingWriteRetry.RetryUntil(monitoring.LastKeepAlive, _configuration.InvisibilityTimeout), stoppingToken);

    /// <summary>
    /// Saves and commits a finalization; false when the row is no longer this run's (#347). The update is
    /// guarded by the run id the claim stamped (a concurrency token): a job taken back by StaleJobRecovery and
    /// claimed again carries another run id, so the save updates nothing and EF reports a concurrency
    /// conflict, as it does for a row deleted while the job ran. Nothing of this attempt is then written or
    /// counted: the row belongs to the new run, or to nobody.
    /// <para>
    /// The cancellation mode is a token too (#490), so a job cancelled or deleted while it ran, which the attempt
    /// does not know, is a conflict as well. A conflict is therefore answered by reading the mode the row now
    /// carries, while it is still this run's, and saving once more expecting it, with a failed or requeued
    /// attempt turned into what the request asks (<paramref name="ifCancelled"/>, rule 8.5). The read happens
    /// only after a conflict: an attempt nobody cancelled sends what it always sent. Each further try expects a
    /// mode the row did not have at the last one, and there are three, so this ends.
    /// </para>
    /// </summary>
    private async Task<bool> CommitFinalizationAsync(DbContext workerContext, IDbContextTransaction transaction, Job job, PendingCancellation? ifCancelled)
    {
        var mode = CancellationModeOf(workerContext, job);
        if (ifCancelled != null && PendingCancellation.Overrides(job.CurrentState, mode.OriginalValue))
        {
            // Should the request change again before the save (a delete over the cancel just applied), the next
            // try ends the job as that one asks and replaces this final row, as the dispatcher's resend does.
            ifCancelled = FinalizeAsCancelled(workerContext, job, ifCancelled, mode.OriginalValue);
        }

        try
        {
            await workerContext.SaveChangesAsync(default);
        }
        catch (DbUpdateConcurrencyException ex) when (ConcurrencyConflicts.IsRowConflict(ex))
        {
            // The log rows may have gone out in the same command as the refused update, so this transaction is
            // given up and, if the row is still this run's, everything is sent again.
            await transaction.RollbackAsync(default);
            await using var second = await workerContext.Database.BeginTransactionAsync(default);
            var stored = await StoredCancellationModeAsync(workerContext, job);
            if (stored is { } requested && requested != mode.OriginalValue)
            {
                mode.OriginalValue = requested;

                return await CommitFinalizationAsync(workerContext, second, job, ifCancelled);
            }

            DiscardRefused(job);

            return false;
        }

        await transaction.CommitAsync(default);
        CommitStagedCounters();

        return true;
    }

    // A finalizing write the row refused: it is no longer this run's (an earlier attempt of this run committed with its
    // reply lost, the job was deleted, or it was taken back and claimed again). Nothing of the attempt is counted.
    private void DiscardRefused(Job job)
    {
        ClearStaged();
        _logger.LogInformation(
            "Discarding the completion of job {jobId}: its row no longer exists, or was taken back and claimed again while this run held it",
            job.Id);
    }

    // The cancellation mode of the job's row while it is still Processing and still this run's; null once it is
    // not. Read only after a refused finalizing write.
    private async Task<CancellationMode?> StoredCancellationModeAsync(DbContext workerContext, Job job)
    {
        var runId = _claimedRunId;

        return await workerContext.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == job.Id)
            .Where(x => x.CurrentState == State.Processing)
            .Where(x => x.RunId == runId)
            .Select(x => (CancellationMode?)x.CancellationMode)
            .FirstOrDefaultAsync(default);
    }

    // The single-worker half of what CompletionBatch does with a refused completion: the two move together.
    // The failure's own log row and its error occurrence stay, since the handler did throw.
    private PendingCancellation FinalizeAsCancelled(DbContext context, Job job, PendingCancellation ifCancelled, CancellationMode mode)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        foreach (var log in _finalizationLogs.Where(ifCancelled.IsReplaced))
        {
            context.Entry(log).State = EntityState.Detached;
        }

        _finalizationLogs.RemoveAll(ifCancelled.IsReplaced);

        var cancelled = ifCancelled.Apply(job, mode, now);
        context.Set<JobLog>().Add(cancelled.Log);
        _finalizationLogs.Add(cancelled.Log);

        ClearStaged();
        foreach (var key in cancelled.CounterKeys)
        {
            EmitCounter(key, 1);
        }

        return ifCancelled.After(cancelled);
    }

    // The single-worker half of the dispatcher's hand-back (NeverStartedHandBack, rule 8.33): the job goes back to the
    // queue, counted nowhere, and is announced once committed. A write that fails leaves it Processing for stale job
    // recovery, as before there was a hand-back.
    private async Task<bool> HandBackAsync(DbContext workerContext, Job job, JobLogCollector logCollector, JobProgressCollector progressCollector)
    {
        try
        {
            await using var endTransaction = await BeginFinalizingTransactionAsync(workerContext, job);
            var handBack = NeverStartedHandBack.Apply(job, _workerId, _timeProvider.GetUtcNow().UtcDateTime, _configuration.JobExpirationTimeout);
            ClearCancellationMode(workerContext, job);
            workerContext.Set<JobLog>().Add(handBack.Log);
            _finalizationLogs.Add(handBack.Log);
            if (_configuration.EnableHandlerLogging)
            {
                await SaveJobLogs(workerContext, logCollector);
            }

            await SaveProgressRows(workerContext, progressCollector);

            if (!await CommitFinalizationAsync(workerContext, endTransaction, job, handBack.IfCancelled))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException or InvalidOperationException or ObjectDisposedException)
        {
            ClearStaged();
            _logger.LogWarning(ex, "Could not hand job {id} back to the queue; stale job recovery takes it over", job.Id);

            return false;
        }

        if (job.CurrentState == State.Enqueued)
        {
            await NotificationDispatch.DispatchAsync([NeverStartedHandBack.Announcement(job)], _signals, _notificationTransport, CancellationToken.None);
        }

        return true;
    }

    // DeleteJob sets CancellationMode on the ROW while this worker holds the entity it claimed, which
    // still reads None. Assigning None is then no change to EF and the column would be left out of the
    // finalizing UPDATE, leaving a finished job marked Graceful ("Cancelling..." on the dashboard for
    // ever). Marking the property modified puts it in the UPDATE the worker issues anyway; the
    // dispatcher path already writes it (CompletionBatch.MarkFinalizedColumns).
    private static void ClearCancellationMode(DbContext context, Job job)
    {
        job.CancellationMode = CancellationMode.None;
        CancellationModeOf(context, job).IsModified = true;
    }

    // By name: the lambda form builds an expression tree on every call, and this runs for every job.
    private static PropertyEntry<Job, CancellationMode> CancellationModeOf(DbContext context, Job job) =>
        context.Entry(job).Property<CancellationMode>(nameof(Job.CancellationMode));

    /// <summary>
    /// Finalizes job state: clears worker fields, adds counters and log entry.
    /// State must be set on the job before calling this method.
    /// </summary>
    private void FinalizeJobState(DbContext context, Job job, Exception? error, double? durationMs, JobOutcome? outcome = null, DateTime? totalDeadlineUtc = null, long incomingAttempts = 0)
    {
        var state = job.CurrentState;
        ClearCancellationMode(context, job);
        job.CurrentWorkerId = null;
        job.LastKeepAlive = null;
        job.RunId = null;

        // Cleared here and set again only by the states that expire (Completed, Deleted). A job that is
        // re-finalized after a failed completion write was already given an expiry by the Completed
        // branch; left in place, a Failed job would be deleted by ExpirationCleanup, which never happens
        // to a failed job (rule 8.2).
        job.ExpireAt = null;

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var hourSuffix = OutcomeStatKeys.HourSuffix(now);
        var tierSuffix = MetricTiers.Suffix(MetricTier.Fine, now, _configuration.FineResolutionMinutes);
        string? executionToken = null;
        string? requeueReason = null;
        var deadlineMissed = false;

        // Every caught exception (retry attempt or terminal) appends one row to the error-grouping inbox in
        // THIS existing save — no fingerprint computed here (that's the aggregator, off the hot path §8.29).
        if (error != null && _configuration.ErrorGroupingInterval != null)
        {
            var culprit = string.IsNullOrEmpty(job.Type) ? "job" : WarpTelemetry.GetShortTypeName(job.Type);
            context.Set<ErrorOccurrence>().Add(
                ErrorOccurrenceFactory.FromException(ErrorSource.Job, error, culprit, job.TraceId, _configuration.ApplicationName, now, _configuration.ApplicationVersion, _configuration.ApplicationEnvironment, job.Id));
        }

        if (state == State.Completed)
        {
            job.ExpireAt = now.Add(_configuration.JobExpirationTimeout);
            AddCounters(OutcomeStatKeys.Succeeded, hourSuffix);

            // Always-on execution meters (null-listener, zero cost) — emitted regardless of JobMetricsSink, once the
            // job's run is over (RecordStagedMeters).
            executionToken = JobStatsKeys.SucceededToken;

            // jobstat Counter rows back the dashboard's per-type/per-handler aggregates; skipped under the
            // Otel sink (the meters carry the data) — the finalization-path perf win. Counter writes only.
            if (_configuration.JobMetricsSink is RecordingSink.Database or RecordingSink.Both)
            {
                AddJobStatsCounters(job, JobStatsKeys.SucceededToken, durationMs, tierSuffix);
            }
        }
        else if (state == State.Failed)
        {
            AddCounters(OutcomeStatKeys.Failed, hourSuffix);

            executionToken = JobStatsKeys.FailedToken;

            if (_configuration.JobMetricsSink is RecordingSink.Database or RecordingSink.Both)
            {
                AddJobStatsCounters(job, JobStatsKeys.FailedToken, durationMs, tierSuffix);
            }
        }
        else if (state == State.Deleted)
        {
            job.ExpireAt = now.Add(_configuration.JobExpirationTimeout);
            AddCounters(OutcomeStatKeys.Deleted, hourSuffix);
        }
        else if (state == State.Enqueued || state == State.Scheduled)
        {
            // Covers retry backoff and Mutex Wait — anything that puts the job back on the queue.
            AddCounters(OutcomeStatKeys.Requeued, hourSuffix);

            // Always-on meter — the countable signal concurrency and rate limiting never had (they emit
            // spans, which are sampled). It sits HERE, beside the state total it must agree with, and NOT
            // in the reason block below: JobOutcome.Reason is nullable and JobOutcome is public API, so a
            // user-written pipeline behaviour can validly reschedule without one. Emitting only for
            // reason-bearing outcomes would let an "always-on" meter undercount requeues the state total
            // already recorded. Those fall under the same bounded "unknown" token the reason map uses —
            // reason only, never the concurrency or rate-limit key, which are unbounded and PII-adjacent
            // (§1.2) and stay on the span.
            requeueReason = outcome?.Reason is { } reasonOfRequeue ? OutcomeReasonTokens.For(reasonOfRequeue) : OutcomeReasonTokens.Unknown;
        }

        // Reason breakdown. Joins the SaveChanges the state total above already rides, so this adds no
        // round-trip to the hot path (§0.2/§6.1) — just a field read and a switch. A completed job carries
        // no reason, so the happy path writes exactly what it wrote before.
        //
        // Written INDEPENDENTLY of the state total, not derived from it: a reader never has to sum the
        // reasons to get a total, and an outcome with no attributable reason (a plain handler throw with no
        // addon involved) still lands in the total, showing up as the unattributed remainder.
        //
        // There is deliberately NO stats:unsuccessful row. "Not Completed" is exactly failed + deleted, and
        // ten sites write those two keys (worker cancellation, DeleteJob, BulkDelete, crash recovery, …).
        // A stored umbrella has to be maintained at every one of them or it silently under-reports, which is
        // what it did; the Counters page derives it on read instead, where it cannot drift.
        if (outcome?.Reason is { } reason)
        {
            if (OutcomeStatKeys.StateToken(state) is { } stateToken)
            {
                AddCounters(OutcomeStatKeys.Reason(stateToken, reason), hourSuffix);
            }

            // Distinct jobs that entered retry, as opposed to the retry EVENTS counted above. A job retried
            // 15 times is 15 events but one job, and "how many jobs are thrashing" was unanswerable.
            //
            // No schema column for this: the per-job counter already exists as RetriedTimes in Job.Metadata,
            // read above for the span tag BEFORE the handler ran — so an incoming count of 0 on a retry
            // outcome is exactly this job's first retry. Reusing that read also keeps the worker free of any
            // dependency on the Retry addon (the literal key is pinned to the property name by a test).
            if (reason == OutcomeReason.Retry && incomingAttempts == 0)
            {
                AddCounters(OutcomeStatKeys.RetriedJobs, hourSuffix);
            }
        }

        // Deadline attainment (§8.30): this job carried a Total-scope timeout deadline (§8.7). Emit the
        // attainment denominator on every terminal outcome and a miss whenever the wall clock is past the
        // deadline at finalization — a Total-scope deadline is a time bound, so completing LATE is a miss just
        // as failing/deleting late is (a handler that ignores its cancellation token can reach Completed past
        // the deadline, §8.5). A job that reached a terminal state before the deadline keeps now < deadline ⇒
        // not a miss. Meter is always-on; the DeadlineKeys Counter fold is sink-gated (§8.24), mirroring jobstat.
        if (totalDeadlineUtc is { } deadline && state is State.Completed or State.Failed or State.Deleted)
        {
            // A job the timeout itself ended is a miss whatever the clock reads here. The timeout runs on a
            // timer and this compares wall-clock instants, so the finalization of a job killed AT its
            // deadline can land a few milliseconds before it and would otherwise count as met.
            var missed = now >= deadline || outcome?.Reason == OutcomeReason.Timeout;
            deadlineMissed = missed;

            if (_configuration.JobMetricsSink is RecordingSink.Database or RecordingSink.Both)
            {
                var type = string.IsNullOrEmpty(job.Type) ? "job" : job.Type;
                foreach (var counter in DeadlineKeys.Build(type, missed, _configuration.ApplicationName, tierSuffix))
                {
                    EmitCounter(counter.Key, counter.Value);
                }
            }
        }

        _stagedMeters = new JobMeters(job.Type, job.HandlerType, job.Queue, executionToken, durationMs, requeueReason, deadlineMissed);

        // Event-type, level, and split-on-retry are shared with WarpDispatcherWorker via
        // FinalizationLogs.Build — both worker paths emit identical log shapes.
        foreach (var log in FinalizationLogs.Build(job, error, durationMs, _workerId, now, outcome))
        {
            context.Set<JobLog>().Add(log);
            _finalizationLogs.Add(log);
        }
    }

    private async Task SaveJobLogs(DbContext context, JobLogCollector collector)
    {
        var entries = collector.Drain();
        if (entries.Count == 0)
        {
            return;
        }

        await context.Set<JobLog>().AddRangeAsync(entries);
        _diagnosticLogs.AddRange(entries);
    }

    private async Task SaveProgressRows(DbContext context, JobProgressCollector collector)
    {
        var entries = collector.Drain();
        if (entries.Count == 0)
        {
            return;
        }

        await context.Set<JobLog>().AddRangeAsync(entries);
        _diagnosticLogs.AddRange(entries);
    }

    /// <summary>
    /// The single place a counter increment leaves this worker.
    /// <para>
    /// Normally it is summed into the process-wide <see cref="WarpCounterBuffer"/> and written out by
    /// <c>CounterBufferFlusher</c> as one row per distinct key per interval, rather than a row per
    /// increment riding the finalizing SaveChanges. A finalizing job emits ~20 increments against the
    /// same ~20 keys, so at 500k jobs that was ten million rows folding down to twenty.
    /// </para>
    /// <para>
    /// Staged, not buffered: the increment is held on the worker until the unit of work it belongs to
    /// COMMITS, then moved to the shared buffer by <see cref="CommitStagedCounters"/>. An attempt whose
    /// transaction rolls back therefore contributes nothing, exactly as the per-increment rows did when
    /// they rode the finalizing SaveChanges. The flush window is still lossy on an ungraceful exit
    /// (§6.2 — counters are diagnostics, not an audit trail), but a rollback is not a loss case.
    /// </para>
    /// </summary>
    private void EmitCounter(string key, int value)
    {
        _stagedCounters.Add((key, value));
    }

    /// <summary>
    /// Opens the transaction that finalizes a job, discarding anything still staged from an attempt
    /// that never committed.
    /// <para>
    /// Every finalization arm — success, graceful cancel and failure — stages its increments INSIDE
    /// this transaction, so starting one is exactly the moment the previous unit of work is known to
    /// be over. Clearing here rather than in each arm is the point: when the success arm's
    /// SaveChanges or COMMIT throws, the write is tried again (a transient failure, WriteFinalizationAsync) or
    /// control lands in the failure arm, which finalizes the job a second time and commits. Without this, that second commit hands the buffer BOTH sets and the
    /// job is counted as succeeded and failed — <c>stats:succeeded</c> and <c>stats:failed</c> both
    /// move for one job, breaking the reconciliation §8.33 requires and letting the attributed reason
    /// breakdown exceed its own state total.
    /// </para>
    /// <para>
    /// Clearing at the top of each arm would work today and rot tomorrow: a new arm is written by
    /// copying an existing one, and the clear is the line with no visible effect on the path being
    /// copied. Pairing it with the transaction start makes it impossible to open a finalizing
    /// transaction without it.
    /// </para>
    /// </summary>
    private async Task<IDbContextTransaction> BeginFinalizingTransactionAsync(DbContext workerContext, Job job)
    {
        ClearStaged();

        if (_finalizationAttempted)
        {
            // An earlier finalizing attempt on this job did not commit, and this one finalizes the same
            // tracked job to a different outcome. Three things of the abandoned attempt would otherwise
            // leak into this write. First, its terminal log row, which is still Added when the save threw,
            // so the job would get a Completed log beside its Failed one. Second, what EF believes the
            // row holds: when the save went through and the COMMIT threw, the change tracker has accepted
            // the abandoned values while the database rolled them back, so a column this attempt sets to
            // the same value (the cleared worker id and keep-alive) would not be written and the Failed
            // row would keep them. Marking the whole row modified writes every column from the entity,
            // payload included, and that cost is paid only on this path.
            foreach (var log in _finalizationLogs)
            {
                var entry = workerContext.Entry(log);
                if (entry.State == EntityState.Added)
                {
                    entry.State = EntityState.Detached;
                }
            }

            // Third, the diagnostic rows. When the abandoned attempt's save went through and its COMMIT
            // threw, EF accepted them as saved (Unchanged) while the database rolled them back, so this
            // write would leave them out and the job would lose its "Processing" row, its handler's log
            // lines and its progress. A save that threw left them Added, which this write inserts anyway.
            foreach (var log in _diagnosticLogs)
            {
                var entry = workerContext.Entry(log);
                if (entry.State == EntityState.Unchanged)
                {
                    entry.State = EntityState.Added;
                }
            }

            // Fourth, its error occurrence, still Added when the save threw: the ending staged now adds its own.
            foreach (var occurrence in workerContext.ChangeTracker.Entries<ErrorOccurrence>().Where(x => x.State == EntityState.Added).ToList())
            {
                occurrence.State = EntityState.Detached;
            }

            workerContext.Entry(job).State = EntityState.Modified;

            // The run id is the concurrency token the update is guarded by (#347). When the abandoned
            // attempt's save went through and its COMMIT threw, EF accepted the cleared run id as the row's
            // value while the database rolled it back: guarded on null, this write would find no row and
            // be discarded, leaving the job Processing. The row still holds the claim's run id.
            workerContext.Entry(job).Property(x => x.RunId).OriginalValue = _claimedRunId;
        }

        _finalizationLogs.Clear();
        _finalizationAttempted = true;

        // Still here when the job finished before the monitor's first flush: it goes with this write.
        // Not one of _finalizationLogs, so an attempt that fails leaves it in place for the next.
        if (_processingLog.Take() is { } processing)
        {
            workerContext.Set<JobLog>().Add(processing);
            _diagnosticLogs.Add(processing);
        }

        // No savepoint around the finalizing save (rule 6.12): a save that fails abandons this transaction,
        // and the arm that finalizes again opens a new one. The SAVEPOINT / RELEASE pair EF adds by
        // default was two statements on every job.
        workerContext.Database.AutoSavepointsEnabled = false;

        return await workerContext.Database.BeginTransactionAsync(default);
    }

    /// <summary>
    /// Moves everything staged for the just-committed unit of work into the shared buffer. Called after
    /// each commit; staged increments left behind by a unit of work that threw are dropped by whichever
    /// comes first — the next finalizing transaction on this job
    /// (<see cref="BeginFinalizingTransactionAsync"/>) or the next job's iteration.
    /// </summary>
    private void CommitStagedCounters()
    {
        foreach (var (key, value) in _stagedCounters)
        {
            _counterBuffer.Add(key, value);
        }

        if (_stagedStats is { } stats)
        {
            JobStatsKeys.Expand(stats, 1, stats.DurationMs ?? 0, _counterBuffer.Add);
        }

        ClearStaged();
    }

    // The meters of the ending the job's last finalizing attempt staged, recorded once per run of the job.
    private void RecordStagedMeters()
    {
        if (_stagedMeters is not { } meters)
        {
            return;
        }

        _stagedMeters = null;
        if (meters.ExecutionToken is { } token)
        {
            WarpTelemetry.RecordJobExecution(meters.Type, meters.HandlerType, token, meters.DurationMs, _configuration.ApplicationName);
        }

        if (meters.RequeueReason is { } reason)
        {
            WarpTelemetry.RecordJobRequeued(meters.Type, meters.Queue, reason, _configuration.ApplicationName);
        }

        if (meters.DeadlineMissed)
        {
            WarpTelemetry.RecordDeadlineMiss(meters.Type, meters.Queue, _configuration.ApplicationName);
        }
    }

    // Everything staged for a unit of work, dropped together: the increments and the job's statistics.
    private void ClearStaged()
    {
        _stagedCounters.Clear();
        _stagedStats = null;
    }

    // A stats: key and its hourly sibling, always together (rule 8.33).
    private void AddCounters(string key, string hourSuffix)
    {
        EmitCounter(key, 1);
        EmitCounter(OutcomeStatKeys.Hourly(key, hourSuffix), 1);
    }

    // Per-job-TYPE + per-HANDLER execution counters (§8.19 multi-app observability), sliced by this worker
    // process's executor ApplicationName. Counter writes only — no reads/orchestration — so the fetch/execute
    // hot path stays sacred (§0.2/§6.1). Rides the standard Counter→Statistic fold; the fine (5-min) tier is
    // downsampled to hourly then daily by StatisticRollup (§8.30).
    private void AddJobStatsCounters(Job job, string outcomeToken, double? durationMs, string tierSuffix)
    {
        _stagedStats = JobStatsKeys.Sample(job, outcomeToken, durationMs, _configuration.ApplicationName, tierSuffix);
    }

    private readonly record struct JobMeters(string? Type, string? HandlerType, string Queue, string? ExecutionToken, double? DurationMs, string? RequeueReason, bool DeadlineMissed);

    // The monitor found the row no longer this run's: StaleJobRecovery took the job back while the handler ran, and it
    // may be running again elsewhere (#576). The job is that run's, so the attempt ends without a write, however its
    // handler ended (returned, threw, cancelled, host stopping): no state, no log row, no counter, no error occurrence,
    // no outcome recorded. Checked once the handler has ended, before anything of an outcome is composed (lockstep
    // with WarpDispatcherWorker, rule 8.33). The finally block disposes the handler scope and clears the contexts.
    private void EndTakenOver(RunningJobMonitor.IWatchedJob monitoring, Activity? activity)
    {
        monitoring.Dispose();
        ClearStaged();
        JobAttempt.RecordTakenOver(activity);
    }

    // What a finalizing write did, for the wake that follows it.
    private enum FinalizingWrite
    {
        NotWritten = 1,
        Written = 2,
        RefusedOnRetry = 3,
    }
}
