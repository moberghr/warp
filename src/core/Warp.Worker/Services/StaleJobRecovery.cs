using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Concurrency;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Handlers;
using Warp.Core.Helper;
using Warp.Core.Logging;
using Warp.Core.NoRestart;
using Warp.Core.Notifications;
using Warp.Core.Services;
using Warp.Core.Webhooks;

namespace Warp.Worker.Services;

/// <summary>
/// Crash recovery for stalled in-flight work, in two sweeps. Jobs: finds rows in
/// <see cref="State.Processing"/> whose worker stopped refreshing <c>LastKeepAlive</c> past
/// <see cref="WarpServerConfiguration.InvisibilityTimeout"/> and either requeues them, fails them, or
/// honors a pending cancellation. Webhook deliveries: finds <c>Pending</c> rows whose executor job was
/// lost to a faulted outcome commit (<c>NextAttemptAt</c> more than
/// <c>WarpConfiguration.WebhookStuckDeliveryGrace</c> past) and stages a fresh executor job for each.
/// <para>
/// Both sweeps run on the server context (§2.14), so both share ONE connection: the guarded
/// <c>NextAttemptAt</c> claim and the executor job it stages commit together with the task host's lock
/// transaction, and the live-job probe cannot block on Job row locks the stale-job sweep is still holding.
/// </para>
/// </summary>
internal sealed class StaleJobRecovery<TContext> : IServerTask
    where TContext : DbContext
{
    private const int StuckDeliveryBatchSize = 100;

    // Job ids per statement of the recovery-count read, sent as ONE parameter (EF.Parameter): one statement for
    // any ordinary pass, bounded after a whole fleet went down.
    private const int RecoveryCountIdsPerStatement = 1000;

    // The level crash recovery has always written on its Requeued row (manual and bulk requeues write
    // "Information"), which is how the recovery count tells the two apart without a column.
    private const string RecoveryRequeueLevel = "Warning";

    private readonly DbContext _context;
    private readonly TimeProvider _time;
    private readonly IWarpSqlQueries<TContext> _sqlQueries;
    private readonly WarpServerConfiguration _configuration;
    private readonly WebhookSendBehavior _webhookBehavior;
    private readonly IWarpNotificationTransport _notificationTransport;
    private readonly ServerTaskSignals<TContext> _signals;

    // Wake-ups buffered until the sweep's transaction COMMITS, for the same reason as the meters below and
    // per §8.9/§8.25 — a wake fired from ExecuteAsync points workers at rows the lock transaction has not
    // committed yet, and they go back to sleep having found nothing. A set because both sweeps contribute
    // and a queue only needs announcing once (Notification is a record struct).
    private readonly HashSet<Notification> _pendingNotifications = [];

    // Requeue meter emissions buffered until the sweep's transaction COMMITS. Under the task host this
    // method runs inside the lock transaction (LocksWithTransaction, §8.25) — SaveChangesAsync only
    // flushes, and an inline emission would record requeues a rollback then undoes, which the next sweep
    // re-records: the meter drifts permanently above the DB counter it mirrors. The task is scoped (one
    // instance per iteration), so the buffer never outlives its run.
    private readonly List<(string? Type, string Queue)> _pendingRequeueMeters = [];

    public StaleJobRecovery(
        IWarpServerContext serverContext,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider time,
        IWarpSqlQueries<TContext> sqlQueries,
        IOptions<WarpServerConfiguration> configuration,
        IOptions<WebhookSendBehavior> webhookBehavior,
        IWarpNotificationTransport notificationTransport,
        ServerTaskSignals<TContext> signals)
    {
        _context = serverContext.Context;
        _time = time;
        _sqlQueries = sqlQueries;
        _configuration = configuration.Value;
        _webhookBehavior = webhookBehavior.Value;
        _notificationTransport = notificationTransport;
        _signals = signals;
    }

    public string Name => "StaleJobRecovery";

    public string? LockKey => "warp:stale-job-recovery";

    public TimeSpan? DefaultInterval => _configuration.StaleJobRecoveryInterval;

    public bool RerunImmediately => false;

    public async Task<string?> ExecuteAsync(CancellationToken ct)
    {
        var result = await RecoverStaleJobsAsync(ct);
        var stuckDeliveries = await RecoverStuckWebhookDeliveriesAsync(ct);

        if (result.Total == 0 && stuckDeliveries == 0)
        {
            return null;
        }

        var limitPart = result.LimitReached == 0 ? string.Empty : $", {result.LimitReached} of them at the recovery limit";
        var message = $"Recovered {result.Total} stale jobs ({result.Requeued} requeued, {result.Failed} failed{limitPart}, {result.Deleted} deleted)";

        return stuckDeliveries == 0 ? message : $"{message}; re-enqueued {stuckDeliveries} stuck webhook deliveries";
    }

    internal async Task<StaleJobRecoveryResult> RecoverStaleJobsAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var cutoff = now - _configuration.InvisibilityTimeout;
        var restartByDefault = _configuration.RestartStaleJobsByDefault;

        // FOR NO KEY UPDATE SKIP LOCKED requires a wrapping transaction to keep the row
        // lock alive past the SELECT statement. The task host's transaction (ServerTaskRunner) provides
        // that wrap for the production hot path, but direct callers (tests, admin triggers
        // through DI) don't get it. Detect and open one only when needed — opening a nested
        // tx under the task host's transaction would throw InvalidOperationException.
        var hasOuterTx = _context.Database.CurrentTransaction != null;
        await using var ownedTx = hasOuterTx
            ? null
            : await _context.Database.BeginTransactionAsync(ct);

        var staleJobs = await _sqlQueries.LockStaleProcessingJobsAsync(_context, cutoff, ct);

        // A pending cancel or delete, then the restart setting, decide before the limit is looked at; the count is
        // read only for the jobs that would otherwise be requeued, in one read for the whole pass.
        var restartable = staleJobs
            .Where(x => x.CancellationMode == CancellationMode.None)
            .Where(x => ReadCanBeRestarted(x.Metadata) ?? restartByDefault)
            .Select(x => x.Id)
            .ToHashSet();

        // Warp's own webhook executors are outside the limit: the delivery row carries its own attempt budget, and a
        // failed executor would leave a pending exhausted callback with no automatic rerun, or a Pending delivery
        // that the stuck-delivery sweep hands to a fresh executor with no recovery history (§8.20, §8.36).
        var limited = staleJobs
            .Where(x => restartable.Contains(x.Id))
            .Where(x => !WebhookExecutorJobs.IsExecutorType(x.Type))
            .Select(x => x.Id)
            .ToHashSet();
        var maxRecoveries = _configuration.MaxJobRecoveries;
        var recoveries = await CountRecoveriesAsync(maxRecoveries == null ? [] : limited, ct);
        var waitUntil = RecoveryStamp.WaitUntil(now, _configuration.InvisibilityTimeout, maxRecoveries);

        var requeued = 0;
        var failed = 0;
        var deleted = 0;
        var optedOut = 0;
        var limitReached = 0;

        // One Counter row per key carrying the sweep's count, lifetime and hourly alike.
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var hourSuffix = OutcomeStatKeys.HourSuffix(now);

        foreach (var job in staleJobs)
        {
            job.CurrentWorkerId = null;
            job.LastKeepAlive = null;
            job.RunId = null;

            if (job.CancellationMode != CancellationMode.None)
            {
                // A cancel or a delete was pending (§8.5): the job ends exactly as the worker's cancelled arm ends it
                // (CancelledFinalization: state, expiry from JobExpirationTimeout, counters, log row), and is not
                // restarted whatever its restart setting says. No worker id: no worker wrote it.
                var ending = CancelledFinalization.Build(job.CancellationMode, job.Id, null, now, _configuration.JobExpirationTimeout, null);
                job.CurrentState = ending.State;
                job.CancellationMode = CancellationMode.None;
                job.ExpireAt = ending.ExpireAt;
                _context.Set<JobLog>().Add(ending.Log);
                foreach (var key in ending.CounterKeys)
                {
                    Count(counts, key, 1);
                }

                if (ending.State == State.Failed)
                {
                    failed++;
                }
                else
                {
                    deleted++;
                }

                AnnounceFinalized(job);

                continue;
            }

            var recoveredBefore = recoveries.GetValueOrDefault(job.Id);
            if (limited.Contains(job.Id) && recoveredBefore >= maxRecoveries)
            {
                // The job has already been requeued MaxJobRecoveries times since its last manual requeue and its
                // worker is gone again: a job that takes its process down would otherwise run again for good.
                job.CurrentState = State.Failed;
                job.ExpireAt = null;
                limitReached++;
                _context.Set<JobLog>().Add(new JobLog
                {
                    JobId = job.Id,
                    EventType = JobLogEventTypes.Failed,
                    Timestamp = now,
                    Level = "Error",
                    Message = $"Failed by crash recovery — its worker stopped responding again after crash recovery had requeued it {recoveredBefore} times (MaxJobRecoveries = {maxRecoveries})",
                });
                failed++;
                AnnounceFinalized(job);

                continue;
            }

            if (restartable.Contains(job.Id))
            {
                job.CurrentState = State.Enqueued;

                // The lost run may still hold the job's concurrency slot through a session the database keeps open
                // (#585): stamped, a Skip-mode refusal of the next attempt reschedules instead of deleting, until the
                // time the recovery limit allows. On the row this pass writes anyway: no column, no statement.
                job.Metadata = RecoveryStamp.Stamp(job.Metadata, now, waitUntil);
                _context.Set<JobLog>().Add(new JobLog
                {
                    JobId = job.Id,
                    EventType = JobLogEventTypes.Requeued,
                    Timestamp = now,
                    Level = RecoveryRequeueLevel,
                    Message = "Requeued by crash recovery — worker stopped responding",
                });
                requeued++;

                var queue = WarpQueues.OrDefault(job.Queue);

                // Buffered, not emitted — see _pendingRequeueMeters. The always-on meter moves with the DB
                // counter, per requeue: recovery requeues are one of the two reasons an Otel-only deployment
                // (JobMetricsSink = Otel, no stats: rows) most needs on a dashboard after an incident.
                _pendingRequeueMeters.Add((job.Type, queue));

                // A requeue is an enqueue site and must announce itself like every other one (§6.3/§2.9).
                // CapturePending cannot see it — that walks the change tracker for ADDED Job rows, and a
                // recovered job is Modified — so the wake is built from the flip itself, as
                // ScheduledJobActivation does for the other Modified→Enqueued site. Without it a recovered
                // job waits out a worker's backoff poll, up to MaxPollingInterval (5 minutes under
                // UseDatabasePush) after a crash, which is exactly when latency matters most.
                _pendingNotifications.Add(new Notification(NotificationKind.JobEnqueued, queue));
            }
            else
            {
                job.CurrentState = State.Failed;
                job.ExpireAt = null;
                optedOut++;
                _context.Set<JobLog>().Add(new JobLog
                {
                    JobId = job.Id,
                    EventType = JobLogEventTypes.Failed,
                    Timestamp = now,
                    Level = "Error",
                    Message = "Failed by crash recovery — job opted out of restart",
                });
                failed++;
                AnnounceFinalized(job);
            }
        }

        // One row per key carrying the batch count, not one per job — CounterAggregator sums either way and
        // this is a sweep, not a hot path. Counts the rows actually flipped, so each key agrees exactly with
        // the log rows written above. Append-only: a recovery outcome is an event that happened. Each key comes
        // with its hourly bucket, never one without the other: a lifetime row with no bucket makes the lifetime
        // total disagree with the sum of its own buckets, which is what the Counters chart plots against.
        CountWithBucket(counts, OutcomeStatKeys.Requeued, requeued, hourSuffix);
        CountWithBucket(counts, OutcomeStatKeys.Reason(OutcomeStatKeys.RequeuedToken, OutcomeReason.Recovery), requeued, hourSuffix);
        CountWithBucket(counts, OutcomeStatKeys.Failed, optedOut + limitReached, hourSuffix);
        CountWithBucket(counts, OutcomeStatKeys.Reason(OutcomeStatKeys.FailedToken, OutcomeReason.RecoveryLimitReached), limitReached, hourSuffix);
        foreach (var (key, count) in counts)
        {
            _context.Set<Counter>().Add(new Counter { Key = key, Value = count });
        }

        await _context.SaveChangesAsync(ct);
        if (ownedTx != null)
        {
            // Direct caller (test, admin trigger): we own the transaction, so this commit is the durable
            // point — drain here. Under the task host ownedTx is null and the host's lock transaction
            // commits after ExecuteAsync returns; the host then invokes OnCommittedAsync, which drains.
            await ownedTx.CommitAsync(ct);
            EmitPendingRequeueMeters();
            await DispatchPendingNotificationsAsync();
        }

        return new StaleJobRecoveryResult(requeued, failed, deleted, limitReached);
    }

    // Post-commit hook (§8.25): the task host calls this only after its lock transaction has committed —
    // and never on a throw/rollback, which leaves the buffers to die with this scoped instance.
    public async Task OnCommittedAsync(CancellationToken ct)
    {
        EmitPendingRequeueMeters();

        await DispatchPendingNotificationsAsync();
    }

    private void EmitPendingRequeueMeters()
    {
        foreach (var (type, queue) in _pendingRequeueMeters)
        {
            WarpTelemetry.RecordJobRequeued(
                type,
                queue,
                OutcomeReasonTokens.For(OutcomeReason.Recovery),
                _configuration.ApplicationName);
        }

        _pendingRequeueMeters.Clear();
    }

    // A Pending WebhookDelivery whose NextAttemptAt is more than WebhookStuckDeliveryGrace past has lost
    // its executor job: the executor's outcome commit faulted after the attempt claim, and the retry job
    // was staged in that same failed transaction. Nothing scans NextAttemptAt by design (§8.20) and
    // Redeliver rejects Pending rows, so this sweep is the only path back.
    //
    // Runs on the server context like the stale-job sweep above, and stages the executor job directly
    // (JobHelper + a Created log — the RecurringJobScheduler / MessageRouter pattern) instead of going
    // through IPublisher, which is bound to the user's TContext. Routing it there put the claim bump and
    // the job on a SECOND connection: they could no longer commit with the task host's lock transaction,
    // and the live-job probe below would wait on the Job row locks RecoverStaleJobsAsync still holds on the
    // first one — under read-committed locking (SQL Server without RCSI) that is a wait on a transaction
    // which cannot commit until this method returns.
    internal async Task<int> RecoverStuckWebhookDeliveriesAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var threshold = now - _configuration.WebhookStuckDeliveryGrace;

        var stuck = await _context.Set<WebhookDelivery>()
            .Where(x => x.Status == WebhookDeliveryStatus.Pending)
            .Where(x => x.NextAttemptAt != null)
            .Where(x => x.NextAttemptAt < threshold)
            .OrderBy(x => x.NextAttemptAt)
            .Take(StuckDeliveryBatchSize)
            .Select(x =>
                new
                {
                    x.Id,
                    x.NextAttemptAt,
                    x.Queue,
                })
            .ToListAsync(ct);

        if (stuck.Count == 0)
        {
            return 0;
        }

        // Same outer-transaction detection as RecoverStaleJobsAsync: the claim bump executes immediately
        // while the staged job waits for SaveChanges, so the two only land together inside a transaction.
        var hasOuterTx = _context.Database.CurrentTransaction != null;
        await using var ownedTx = hasOuterTx
            ? null
            : await _context.Database.BeginTransactionAsync(ct);

        var recovered = 0;
        foreach (var row in stuck)
        {
            // A stuck row is one whose executor job was LOST. If a live job still exists — workers merely
            // backlogged past the grace, or the stale-job sweep above just requeued it — enqueueing another
            // would cost a duplicate (at-least-once) attempt. The payload-substring match is a heuristic
            // (the serialized job carries the delivery id); the executor's attempt claim remains the
            // correctness backstop should it ever miss.
            var queue = _webhookBehavior.ResolveQueue(row.Queue, _configuration);
            if (await HasLiveExecutorJobAsync(row.Id, queue, ct))
            {
                continue;
            }

            // The NextAttemptAt equality check makes the bump a claim — it matches zero rows when another
            // sweep got there first, which is the signal to leave this delivery alone.
            var claimed = await _context.Set<WebhookDelivery>()
                .Where(x => x.Id == row.Id)
                .Where(x => x.Status == WebhookDeliveryStatus.Pending)
                .Where(x => x.NextAttemptAt == row.NextAttemptAt)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(x => x.NextAttemptAt, now + _configuration.WebhookStuckDeliveryGrace),
                    ct);

            if (claimed != 1)
            {
                continue;
            }

            StageExecutorJob(row.Id, queue, now);
            recovered++;
        }

        if (recovered > 0)
        {
            // Captured before the save: CapturePending reads Added Job entries off the change tracker and
            // SaveChanges flips them to Unchanged. Unioned, never assigned — the job sweep above may have
            // buffered its own wakes into the same set.
            _pendingNotifications.UnionWith(NotificationDispatch.CapturePending(_context));

            await _context.SaveChangesAsync(ct);
        }

        if (ownedTx != null)
        {
            // Direct caller (test, admin trigger): we own the transaction, so this commit is the durable
            // point — drain here. Under the task host ownedTx is null and OnCommittedAsync drains instead.
            await ownedTx.CommitAsync(ct);
            await DispatchPendingNotificationsAsync();
        }

        return recovered;
    }

    private Task<bool> HasLiveExecutorJobAsync(Guid deliveryId, string queue, CancellationToken ct) =>
        LiveExecutorJobs(_context, deliveryId, queue).AnyAsync(ct);

    // Executor-job states that mean a stuck-looking delivery still has live work in flight. Only Warp's own executor jobs: an application may have a job of its own that carries the delivery id on this queue, and
    // one that waits (Scheduled, Awaiting) would keep the delivery from ever being recovered.
    internal static IQueryable<Job> LiveExecutorJobs(DbContext context, Guid deliveryId, string queue)
    {
        State[] liveJobStates = [State.Enqueued, State.Scheduled, State.Awaiting, State.Processing];
        var idText = deliveryId.ToString();

        return context.Set<Job>()
            .Where(x => x.Queue == queue)
            .Where(x => liveJobStates.Contains(x.CurrentState))
            .Where(x => EF.Functions.Like(x.Type!, WebhookExecutorJobs.TypePattern))
            .Where(x => x.Message != null)
            .Where(x => x.Message!.Contains(idText));
    }

    private static void CountWithBucket(Dictionary<string, int> counts, string key, int count, string hourSuffix)
    {
        Count(counts, key, count);
        Count(counts, OutcomeStatKeys.Hourly(key, hourSuffix), count);
    }

    // Nothing for a key the sweep flipped no rows for.
    private static void Count(Dictionary<string, int> counts, string key, int count)
    {
        if (count <= 0)
        {
            return;
        }

        counts[key] = counts.GetValueOrDefault(key) + count;
    }

    // Immediate (not scheduled) so signal-driven pickup applies — mirrors the first attempt in SendAsync.
    private void StageExecutorJob(Guid deliveryId, string queue, DateTime now)
        => WebhookExecutorJobs.Stage(_context, deliveryId, queue, now, now, _configuration.ApplicationName, "crash recovery for stuck delivery");

    // A job recovery ends (deleted or failed) is settled work: it can be what completes its batch or
    // message, and a continuation may be waiting on it. The Orchestrator checks what a wake names and
    // sweeps the rest only once per OrchestrationInterval (rule 6.11), so recovery names the job and its
    // parent like a worker does. Buffered with the other wakes and sent after the commit.
    private void AnnounceFinalized(Job job) =>
        _pendingNotifications.Add(new Notification(NotificationKind.JobFinalized, FinalizedParentsPayload.Encode(job.ParentJobId, job.Id)));

    private async Task DispatchPendingNotificationsAsync()
    {
        if (_pendingNotifications.Count == 0)
        {
            return;
        }

        var notifications = _pendingNotifications.ToList();
        _pendingNotifications.Clear();

        // CancellationToken.None: a shutdown mid-iteration still leaves the jobs committed, and another
        // server's workers should hear about them rather than wait out their own backoff.
        await NotificationDispatch.DispatchAsync(notifications, _signals, _notificationTransport, CancellationToken.None);
    }

    // How many times crash recovery has requeued each job since its last manual requeue, from the job's own
    // Requeued log rows: recovery writes them at Warning, a manual or bulk requeue at Information, and a retry or a
    // graceful hand-back writes no Requeued row at all. Each id is one seek on the (JobId, EventType, Timestamp)
    // index, so the read does not grow with the log table, only with the requeues of the jobs in this pass. It runs
    // after the row locks, so no requeue of these jobs can land in between.
    private async Task<Dictionary<Guid, int>> CountRecoveriesAsync(HashSet<Guid> jobIds, CancellationToken ct)
    {
        var counts = new Dictionary<Guid, int>();
        foreach (var chunk in jobIds.Chunk(RecoveryCountIdsPerStatement))
        {
            var rows = await _context.Set<JobLog>()
                .AsNoTracking()
                .Where(x => EF.Parameter(chunk).Contains(x.JobId))
                .Where(x => x.EventType == JobLogEventTypes.Requeued)
                .Select(x =>
                    new
                    {
                        x.JobId,
                        x.Timestamp,
                        x.Level,
                    })
                .ToListAsync(ct);

            foreach (var job in rows.GroupBy(x => x.JobId))
            {
                var lastManual = job
                    .Where(x => !string.Equals(x.Level, RecoveryRequeueLevel, StringComparison.Ordinal))
                    .Max(x => (DateTime?)x.Timestamp);
                counts[job.Key] = job
                    .Count(x => string.Equals(x.Level, RecoveryRequeueLevel, StringComparison.Ordinal) && (lastManual == null || x.Timestamp > lastManual));
            }
        }

        return counts;
    }

    private static bool? ReadCanBeRestarted(string? metadataJson)
    {
        if (string.IsNullOrEmpty(metadataJson))
        {
            return null;
        }

        var dict = MetadataSerializer.Deserialize(metadataJson);
        var meta = MetadataFactory.Create<ICanBeRestartedMetadata>(dict);

        return meta.CanBeRestarted;
    }
}
