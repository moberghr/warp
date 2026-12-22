using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Adapters;
using Warp.Core.BackgroundServices;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Core.Notifiers;
using Warp.Core.RateLimit;

namespace Warp.Worker.Services;

/// <summary>
/// Deletes expired jobs + logs, trims old hourly stats, deletes server logs past their
/// per-task retention, and caps RecurringJobLog history. Also handles count-based
/// cleanup when <see cref="WarpServerConfiguration.MaxExpirableJobCount"/> is set.
/// </summary>
internal sealed class ExpirationCleanup<TContext> : IServerTask
    where TContext : DbContext
{
    private readonly DbContext _context;
    private readonly TimeProvider _time;
    private readonly WarpServerConfiguration _configuration;
    private readonly WarpNotifierDispatcher _notifier;
    private readonly IEnumerable<WarpBackgroundService> _backgroundServices;
    private readonly List<WarpOperationalEvent> _pendingEvents = [];

    public ExpirationCleanup(
        IWarpServerContext serverContext,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider time,
        IOptions<WarpServerConfiguration> configuration,
        WarpNotifierDispatcher notifier,
        IEnumerable<WarpBackgroundService>? backgroundServices = null)
    {
        _context = serverContext.Context;
        _time = time;
        _configuration = configuration.Value;
        _notifier = notifier;
        _backgroundServices = backgroundServices ?? [];
    }

    // Job batches one run of the age pass, and of the count trim, may delete (#578). The run is one transaction
    // (rule 6.2.1): job rows and their logs held that long pin the vacuum horizon, so the job passes stop at 20 like
    // the aggregators' MaxBatchesPerTick, not at the log sweeps' 100, and the host reruns the task while a run
    // deleted anything, so a backlog drains run after run.
    internal const int MaxJobBatchesPerRun = 20;

    public string Name => "ExpirationCleanup";

    public string? LockKey => "warp:expiration-cleanup";

    public TimeSpan? DefaultInterval => _configuration.ExpirationCleanupInterval;

    public async Task<string?> ExecuteAsync(CancellationToken ct)
    {
        var timeExpired = await RunCleanupAsync(ct);
        var countCleaned = _configuration.MaxExpirableJobCount.HasValue
            ? await RunCountBasedCleanupAsync(_configuration.MaxExpirableJobCount.Value, _configuration.ExpirationBatchSize, ct)
            : 0;

        await CleanupRecurringJobLogsAsync(ct);
        await CleanupBackgroundServiceLogsAsync(ct);
        await CleanupOrphanedBackgroundServiceDefinitionsAsync(ct);
        await CleanupExpiredAdapterCallLogsAsync(ct);
        await CleanupAdapterCallLogsByCountAsync(ct);
        await CleanupOrphanedAdapterDefinitionsAsync(ct);
        await CleanupExpiredWebhookDeliveriesAsync(ct);
        await CleanupWebhookDeliveriesByCountAsync(ct);
        await CleanupExpiredEndpointCallLogsAsync(ct);
        await CleanupEndpointCallLogsByCountAsync(ct);
        await CleanupExpiredClientEventLogsAsync(ct);
        await CleanupClientEventLogsByCountAsync(ct);
        await CleanupStaleApplicationInstancesAsync(ct);
        await CleanupExpiredApplicationInstanceLogsAsync(ct);
        await CleanupApplicationInstanceLogsByCountAsync(ct);
        await CleanupExpiredApplicationDeploysAsync(ct);
        await CleanupExpiredReceivedMessagesAsync(ct);
        await CleanupExpiredSentMessagesAsync(ct);
        await CleanupExpiredErrorGroupsAsync(ct);
        await CleanupErrorGroupsByCountAsync(ct);
        await CleanupOrphanErrorOccurrencesAsync(ct);
        await CleanupStaleMetricInstrumentsAsync(ct);
        await CleanupStaleRateLimitBucketsAsync(ct);

        var total = timeExpired + countCleaned;
        if (total == 0)
        {
            return null;
        }

        return countCleaned > 0
            ? $"Cleaned up {timeExpired} expired + {countCleaned} over-threshold jobs"
            : $"Cleaned up {timeExpired} expired jobs";
    }

    // Post-commit (§8.25): the stale sweeps ran inside the host's lock transaction; the host calls this only
    // after that transaction commits. Dispatch the buffered InstanceDown events now. CancellationToken.None
    // so a host shutdown doesn't abandon an alert for an already-committed removal.
    public async Task OnCommittedAsync(CancellationToken ct)
    {
        foreach (var evt in _pendingEvents)
        {
            await _notifier.DispatchAsync(evt, CancellationToken.None);
        }

        _pendingEvents.Clear();
    }

    internal async Task<int> RunCleanupAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var batchSize = _configuration.ExpirationBatchSize;

        // Only delete jobs that have no children at all. Internal nodes of an expired tree
        // wait until their (already-expired) children are cleaned in an earlier tick — this
        // prevents the self-FK fk_job_job_parent_job_id from firing when Take(batchSize)
        // would otherwise return a parent without all of its children. Trees drain one level
        // per tick. Batches are capped per run (MaxJobBatchesPerRun), and each starts at the expiry the
        // last one ended on, so children a running parent holds (#578) are walked past once per run, not
        // once per batch (a parent that became a leaf behind the cursor waits for the next run).
        var deleted = 0;
        var batches = 0;
        DateTime? after = null;
        while (!ct.IsCancellationRequested && batches < MaxJobBatchesPerRun)
        {
            batches++;
            var batch = await ExpiredJobsQuery(_context, now, batchSize, after)
                .ToListAsync(ct);

            if (batch.Count == 0)
            {
                break;
            }

            var expiredJobIds = batch.ConvertAll(x => x.Id);
            after = batch[^1].ExpireAt;

            await StampRecurringFinalStatesAsync(expiredJobIds, ct);

            await _context.Set<JobLog>()
                .Where(x => expiredJobIds.Contains(x.JobId))
                .ExecuteDeleteAsync(ct);

            await _context.Set<Job>()
                .Where(x => expiredJobIds.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            deleted += expiredJobIds.Count;
            if (batch.Count < batchSize)
            {
                break;
            }
        }

        await CleanupServerLogsAsync(now, ct);

        return deleted;
    }

    // Runs whether or not the pass deleted a job: children a running parent holds (#578) can leave a run with expired
    // jobs and nothing to delete, and the server logs must not wait for the parent to end.
    private async Task CleanupServerLogsAsync(DateTime now, CancellationToken ct)
    {
        // Time-bucketed Statistic rows (hist/pcth) are downsampled fine→hourly→daily and pruned by
        // StatisticRollup now (§8.30), not deleted here — it retains coarse history instead of dropping it.
        // Server task runs (rule 6.23) are kept interval x 300, by task name.
        var clusterTasks = await _context.Set<ClusterTask>()
            .Select(x => new { x.Name, x.IntervalSeconds })
            .ToListAsync(ct);

        foreach (var task in clusterTasks)
        {
            var cutoff = now.AddSeconds(-(task.IntervalSeconds ?? 60) * 300);
            await _context.Set<ServerLog>()
                .Where(x => x.TaskName == task.Name)
                .Where(x => x.Timestamp < cutoff)
                .ExecuteDeleteAsync(ct);
        }

        // Everything else (heartbeat failures, a task that no longer exists, rows from before 8.0 that
        // carry only a per-server task id): a day.
        var clusterTaskNames = clusterTasks.ConvertAll(x => x.Name);
        await _context.Set<ServerLog>()
            .Where(x => x.TaskName == null || !clusterTaskNames.Contains(x.TaskName))
            .Where(x => x.Timestamp < now.AddDays(-1))
            .ExecuteDeleteAsync(ct);
    }

    internal async Task<int> RunCountBasedCleanupAsync(int maxCount, int batchSize, CancellationToken ct)
    {
        // Counted once per pass: every row with an expiry, as before, except a child its running parent holds (#578),
        // so a large running batch neither stops the trim nor makes it delete other jobs in its place. Only the choice
        // of what to delete takes leaves (ExpirableQuery).
        var excess = await CountedQuery(_context)
            .CountAsync(ct) - maxCount;
        var totalDeleted = 0;
        var batches = 0;
        DateTime? after = null;

        // Parents a batch turned into leaves that expire before the cursor: the cursor never moves back to them (each
        // move back walked the held rows behind it again), they are merged into the next batch, oldest first.
        var leftBehind = new List<ExpirableJob>();

        // Set once a read from the cursor comes back short: the range past it holds nothing more this run may take, and
        // reading it again would walk its held rows again for nothing.
        var exhausted = false;

        // Capped per run like the age pass (MaxJobBatchesPerRun); the host reruns the task while the excess remains.
        while (totalDeleted < excess && batches < MaxJobBatchesPerRun)
        {
            batches++;

            // Same FK-safety constraint as RunCleanupAsync: only delete leaves so the
            // self-FK fk_job_job_parent_job_id can't fire on a parent whose children
            // happen to land in a different batch. Each batch starts at the expiry the last one ended on, so
            // held children older than that are walked past once per pass, not once per batch.
            // A left-behind parent expires before the cursor and every row the query returns at or after it, so the
            // parents go first and the query reads only the slots they leave (none when they fill the batch): no row
            // it returns is discarded, and the cursor moves past every one.
            var count = Math.Min(excess - totalDeleted, batchSize);
            leftBehind.Sort((x, y) => x.ExpireAt.CompareTo(y.ExpireAt));
            var carried = Math.Min(leftBehind.Count, count);
            var batch = leftBehind.GetRange(0, carried);
            leftBehind.RemoveRange(0, carried);
            if (carried < count && !exhausted)
            {
                var asked = count - carried;
                var read = await OldestExpirableJobsQuery(_context, asked, after)
                    .ToListAsync(ct);
                batch.AddRange(read);
                after = read.Count > 0 ? read[^1].ExpireAt : after;
                exhausted = read.Count < asked;
            }

            if (batch.Count == 0)
            {
                break;
            }

            var jobIds = batch.ConvertAll(x => x.Id);

            // Both delete paths must stamp, or MaxExpirableJobCount silently loses the outcome the
            // age-based sweep preserves.
            await StampRecurringFinalStatesAsync(jobIds, ct);

            await _context.Set<JobLog>()
                .Where(x => jobIds.Contains(x.JobId))
                .ExecuteDeleteAsync(ct);

            await _context.Set<Job>()
                .Where(x => jobIds.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            totalDeleted += jobIds.Count;

            // A parent whose last child this batch took is a leaf now, and it may expire before the cursor: unless the
            // next batches take it, a newer job would go in its place and the cap, once reached, would never take it.
            var parentIds = batch
                .Where(x => x.ParentJobId != null)
                .Select(x => x.ParentJobId!.Value)
                .Distinct()
                .ToList();
            if (parentIds.Count > 0)
            {
                // Once the range is exhausted no read will find a parent past the cursor either, so it is kept too.
                var cursor = after;
                var parents = ExpirableQuery(_context)
                    .Where(x => parentIds.Contains(x.Id));
                if (!exhausted)
                {
                    parents = parents.Where(x => x.ExpireAt < cursor);
                }

                leftBehind.AddRange(await parents
                    .Select(x => new ExpirableJob(x.Id, x.ExpireAt!.Value, x.ParentJobId))
                    .ToListAsync(ct));
            }
        }

        return totalDeleted;
    }

    // The rows the count trim counts: every row with an expiry except one whose parent has not ended (#578).
    internal static IQueryable<Job> CountedQuery(DbContext context) =>
        context.Set<Job>()
            .Where(x => x.ExpireAt != null)
            .Where(x => !context.Set<Job>()
                .Any(p => p.Id == x.ParentJobId
                    && (p.CurrentState == State.Awaiting || p.CurrentState == State.Processing)));

    // The rows both delete paths may take: an expiry, no children left (the self-FK, see RunCleanupAsync), and no
    // parent that has not ended (#578). A child gets its expiry when it finishes, while its batch or message may
    // still run; deleting it then dropped it from the parent's counts, and with every child gone before the
    // Orchestrator's pass the parent was never ended and its continuation never released. A parent that has
    // ended, or whose row no longer exists, holds nothing. The states are literals, so the parent lookup is a
    // primary-key probe per candidate row.
    // Guards: RetentionAwaitingParentTestsBase; cost: ExpirationCleanupMeasurementTestsBase (explicit).
    internal static IQueryable<Job> ExpirableQuery(DbContext context) =>
        CountedQuery(context)
            .Where(x => !x.ChildJobs.Any());

    // Oldest first, so both databases read the expiry index as a range from its start (without the order SQL Server
    // chose a clustered scan once the parent column was needed, a range only while expired rows come early in it).
    internal static IQueryable<ExpirableJob> ExpiredJobsQuery(DbContext context, DateTime now, int batchSize, DateTime? after)
    {
        var query = ExpirableQuery(context)
            .Where(x => x.ExpireAt < now);
        if (after is { } from)
        {
            query = query.Where(x => x.ExpireAt >= from);
        }

        return query
            .OrderBy(x => x.ExpireAt)
            .Select(x => new ExpirableJob(x.Id, x.ExpireAt!.Value, x.ParentJobId))
            .Take(batchSize);
    }

    internal static IQueryable<ExpirableJob> OldestExpirableJobsQuery(DbContext context, int count, DateTime? after)
    {
        var query = ExpirableQuery(context);
        if (after is { } from)
        {
            query = query.Where(x => x.ExpireAt >= from);
        }

        return query
            .OrderBy(x => x.ExpireAt)
            .Select(x => new ExpirableJob(x.Id, x.ExpireAt!.Value, x.ParentJobId))
            .Take(count);
    }

    internal sealed record ExpirableJob(Guid Id, DateTime ExpireAt, Guid? ParentJobId);

    // Preserves a recurring firing's outcome on its audit row before the Job it points at is deleted
    // (§8.9). Deleting a Job nulls RecurringJobLog.JobId (DeleteBehavior.SetNull), so the dashboard
    // could otherwise only report "cleaned up" — and with JobExpirationTimeout at 1 day, that is every
    // run a monthly definition ever made. It also hid Deleted outcomes (a skip-mode concurrency or
    // rate-limit refusal, a graceful cancel) behind the same label as a success. Stamped here rather
    // than at finalization so the worker never pays a lookup on the hot path (§0.2/§6.1).
    //
    // Bounded by construction: the ids are already in hand, RecurringJobLog.JobId is indexed, and a
    // tick with no recurring firing among its expired jobs issues no UPDATE at all. Failed jobs never
    // reach here (ExpireAt stays null, §8.2), so in practice the states are Completed and Deleted.
    private async Task StampRecurringFinalStatesAsync(List<Guid> expiredJobIds, CancellationToken ct)
    {
        var firings = await _context.Set<RecurringJobLog>()
            .Where(x => x.JobId != null)
            .Where(x => expiredJobIds.Contains(x.JobId!.Value))
            .Select(x =>
                new
                {
                    JobId = x.JobId!.Value,
                    State = x.Job!.CurrentState,
                })
            .ToListAsync(ct);

        if (firings.Count == 0)
        {
            return;
        }

        foreach (var group in firings.GroupBy(x => x.State))
        {
            var ids = group.Select(x => x.JobId).ToList();
            var state = group.Key;

            await _context.Set<RecurringJobLog>()
                .Where(x => x.JobId != null)
                .Where(x => ids.Contains(x.JobId!.Value))
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.FinalState, state), ct);
        }
    }

    private const int RecurringJobLogRetentionCount = 100;

    // Keeps RecurringJobLogRetentionCount rows per definition, and the newest non-skipped one is always among them: it is
    // the last run the dashboard reports (RecurringJobService.AttachLastRun), and a disabled definition writes a skipped
    // row per cron occurrence, which would otherwise push it out (#489). It takes one of the slots rather than an extra
    // one, so a trimmed definition sits at the limit and is not picked up again until it gets a new row.
    //
    // Newest is by Id, as in AttachLastRun, and the delete is bounded by an Id cutoff rather than by a list of rows to
    // keep: a firing committed after the cutoff was read is above it, so this can never delete a run it has not seen.
    internal async Task CleanupRecurringJobLogsAsync(CancellationToken ct)
    {
        var recurringJobIds = await _context.Set<RecurringJobLog>()
            .GroupBy(x => x.RecurringJobId)
            .Where(x => x.Count() > RecurringJobLogRetentionCount)
            .Select(x => x.Key)
            .ToListAsync(ct);

        foreach (var recurringJobId in recurringJobIds)
        {
            // 0 when every row is a skip; no row has that id.
            var lastRunId = await _context.Set<RecurringJobLog>()
                .Where(x => x.RecurringJobId == recurringJobId)
                .Where(x => !x.Skipped)
                .OrderByDescending(x => x.Id)
                .Select(x => x.Id)
                .FirstOrDefaultAsync(ct);

            var othersToKeep = lastRunId == 0
                ? RecurringJobLogRetentionCount
                : RecurringJobLogRetentionCount - 1;

            var cutoffId = await _context.Set<RecurringJobLog>()
                .Where(x => x.RecurringJobId == recurringJobId)
                .Where(x => x.Id != lastRunId)
                .OrderByDescending(x => x.Id)
                .Skip(othersToKeep)
                .Select(x => x.Id)
                .FirstOrDefaultAsync(ct);

            // A run still alive keeps its row whatever its age: the one-run check reads the definition's
            // live runs from these rows (RecurringJobRuns), so trimming one would let a second run start.
            await _context.Set<RecurringJobLog>()
                .Where(x => x.RecurringJobId == recurringJobId)
                .Where(x => x.Id != lastRunId)
                .Where(x => x.Id <= cutoffId)
                .Where(x => x.Job == null
                    || (x.Job.CurrentState != State.Enqueued
                        && x.Job.CurrentState != State.Scheduled
                        && x.Job.CurrentState != State.Processing))
                .ExecuteDeleteAsync(ct);
        }
    }

    internal async Task CleanupBackgroundServiceLogsAsync(CancellationToken ct)
    {
        var globalRetentionCount = _configuration.BackgroundServiceLogRetentionCount;
        var globalRetentionAge = _configuration.BackgroundServiceLogRetentionAge;
        var now = _time.GetUtcNow().UtcDateTime;

        // Build per-service retention overrides keyed by Name. When a service supplies
        // an override, it takes precedence over the global WarpServerConfiguration value.
        var perServiceCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var perServiceAge = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);

        foreach (var service in _backgroundServices)
        {
            if (service.LogRetentionCountOverride.HasValue)
            {
                perServiceCount[service.Name] = service.LogRetentionCountOverride.Value;
            }

            if (service.LogRetentionAgeOverride.HasValue)
            {
                perServiceAge[service.Name] = service.LogRetentionAgeOverride.Value;
            }
        }

        // Find all (ServerId, ServiceName) pairs that have any rows. We filter by count
        // inside the loop using the resolved per-service retention value.
        var allInstances = await _context.Set<BackgroundServiceLog>()
            .GroupBy(l => new { l.ServerId, l.ServiceName })
            .Select(g => new { g.Key.ServerId, g.Key.ServiceName, Count = g.Count() })
            .ToListAsync(ct);

        foreach (var instance in allInstances)
        {
            var retentionCount = perServiceCount.TryGetValue(instance.ServiceName, out var overrideCount)
                ? overrideCount
                : globalRetentionCount;

            if (instance.Count <= retentionCount)
            {
                continue;
            }

            // Find the Id of the Nth-most-recent entry (1-based: retain top retentionCount rows).
            var cutoffId = await _context.Set<BackgroundServiceLog>()
                .Where(l => l.ServerId == instance.ServerId)
                .Where(l => l.ServiceName == instance.ServiceName)
                .OrderByDescending(l => l.Id)
                .Skip(retentionCount)
                .Select(l => l.Id)
                .FirstOrDefaultAsync(ct);

            if (cutoffId != 0)
            {
                await _context.Set<BackgroundServiceLog>()
                    .Where(l => l.ServerId == instance.ServerId)
                    .Where(l => l.ServiceName == instance.ServiceName)
                    .Where(l => l.Id <= cutoffId)
                    .ExecuteDeleteAsync(ct);
            }
        }

        // Age-based sweep — per-service age override applies when present; otherwise falls
        // back to the global retention age. Runs independently of the count cap.
        var serviceNamesWithAgeOverride = perServiceAge.Keys.ToList();

        if (serviceNamesWithAgeOverride.Count > 0)
        {
            // Delete rows for services without an age override using the global cutoff.
            var globalAgeCutoff = now.Subtract(globalRetentionAge);
            await _context.Set<BackgroundServiceLog>()
                .Where(l => !serviceNamesWithAgeOverride.Contains(l.ServiceName))
                .Where(l => l.Timestamp < globalAgeCutoff)
                .ExecuteDeleteAsync(ct);

            // For each service with an age override, apply its specific cutoff.
            foreach (var (serviceName, overrideAge) in perServiceAge)
            {
                var overrideAgeCutoff = now.Subtract(overrideAge);
                await _context.Set<BackgroundServiceLog>()
                    .Where(l => l.ServiceName == serviceName)
                    .Where(l => l.Timestamp < overrideAgeCutoff)
                    .ExecuteDeleteAsync(ct);
            }
        }
        else
        {
            // No age overrides — single sweep with the global cutoff.
            var ageCutoff = now.Subtract(globalRetentionAge);
            await _context.Set<BackgroundServiceLog>()
                .Where(l => l.Timestamp < ageCutoff)
                .ExecuteDeleteAsync(ct);
        }
    }

    // Removes BackgroundServiceDefinition rows whose service is no longer registered on any
    // server. Orphan signal: no live BackgroundServiceInstance row references the name AND
    // LastSeenAt is older than the deploy-race grace window. The Instance check is the primary
    // live-presence indicator (Heartbeat task refreshes Instance.LastHeartbeatAt every ~3s,
    // ServerCleanup removes them on server departure); the LastSeenAt threshold protects
    // against deleting and immediately recreating a Definition during a rolling deploy gap
    // (losing FirstSeenAt history but no data). Order relative to CleanupBackgroundServiceLogsAsync
    // doesn't matter: BackgroundServiceLog has a FK cascade from Instance (§8.18), not from
    // Definition, so log rows tied to a deleted Definition were already removed when their
    // Instance disappeared.
    // Deletes AdapterCallLog rows past their stamped ExpireAt. Call logs are diagnostics, not an
    // audit trail (§8.2 stance) — the flusher stamps ExpireAt from the per-adapter / global retention
    // and this sweep drops anything expired. This is the highest-volume adapter table (a row per
    // outbound call under RecordCalls = All), so the delete runs in ExpirationBatchSize id batches.
    // Honest scope of the batching: the whole task tick shares one xact-lock transaction, so row locks
    // accumulate across batches until commit — what batching buys is per-STATEMENT bounds, below SQL
    // Server's ~5k lock-escalation threshold so the table never escalates to a table lock against the
    // flusher's live INSERTs, not earlier lock release. Loops to exhaustion up to MaxSweepBatchesPerTick
    // with any remainder draining next tick.
    //
    // The cap is a backstop: with a sane retention, fresh rows are stamped a future ExpireAt and never
    // requalify against the snapshotted now, so the loop naturally terminates. A pathological zero or
    // negative retention would let the flusher's live INSERTs requalify mid-loop — the cap converts that
    // into bounded work per tick instead of an endless chase.
    private const int DefaultMaxSweepBatchesPerTick = 100;

    // The batches each sweep runs per tick. A seam for tests only, so a handful of rows reaches the cap; never set in
    // production.
    internal int MaxSweepBatchesPerTick { get; init; } = DefaultMaxSweepBatchesPerTick;

    private static TimeSpan StaleRateLimitBucketAge => TimeSpan.FromSeconds(RateLimitAttribute.MaxWindowSeconds) + TimeSpan.FromDays(1);

    internal async Task<int> CleanupExpiredAdapterCallLogsAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var ids = await _context.Set<AdapterCallLog>()
                .Where(x => x.ExpireAt != null)
                .Where(x => x.ExpireAt < now)
                .Select(x => x.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (ids.Count == 0)
            {
                break;
            }

            total += await _context.Set<AdapterCallLog>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            if (ids.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // Deletes EndpointCallLog rows past their stamped ExpireAt (inbound endpoint observability). Same
    // batched, MaxSweepBatchesPerTick-capped shape as the adapter call-log sweep.
    internal async Task<int> CleanupExpiredEndpointCallLogsAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var ids = await _context.Set<EndpointCallLog>()
                .Where(x => x.ExpireAt != null)
                .Where(x => x.ExpireAt < now)
                .Select(x => x.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (ids.Count == 0)
            {
                break;
            }

            total += await _context.Set<EndpointCallLog>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            if (ids.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // Global count cap for EndpointCallLog: keep at most N rows per endpoint (method + route template),
    // deleting the oldest by Timestamp beyond the cap. Distinct endpoints come from the log itself (there
    // is no endpoint-definition table — the inbound feature discovers endpoints from traffic).
    internal async Task<int> CleanupEndpointCallLogsByCountAsync(CancellationToken ct)
    {
        var cap = _configuration.EndpointCallLogRetentionCount;
        if (cap is null or <= 0)
        {
            // null OR a non-positive value = no count cap. Treating 0 as "delete everything each tick"
            // (while the flusher keeps re-inserting) would be a thrash footgun, so 0 disables like null.
            return 0;
        }

        var batchSize = _configuration.ExpirationBatchSize;
        var total = 0;

        var endpoints = await _context.Set<EndpointCallLog>()
            .Select(x => new { x.Method, x.RouteTemplate })
            .Distinct()
            .ToListAsync(ct);

        foreach (var endpoint in endpoints)
        {
            var method = endpoint.Method;
            var route = endpoint.RouteTemplate;
            var batches = 0;

            while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
            {
                batches++;
                var count = await _context.Set<EndpointCallLog>()
                    .Where(x => x.Method == method)
                    .Where(x => x.RouteTemplate == route)
                    .CountAsync(ct);

                if (count <= cap.Value)
                {
                    break;
                }

                var toDelete = Math.Min(count - cap.Value, batchSize);
                var ids = await _context.Set<EndpointCallLog>()
                    .Where(x => x.Method == method)
                    .Where(x => x.RouteTemplate == route)
                    .OrderBy(x => x.Timestamp)
                    .ThenBy(x => x.Id)
                    .Select(x => x.Id)
                    .Take(toDelete)
                    .ToListAsync(ct);

                if (ids.Count == 0)
                {
                    break;
                }

                total += await _context.Set<EndpointCallLog>()
                    .Where(x => ids.Contains(x.Id))
                    .ExecuteDeleteAsync(ct);
            }
        }

        return total;
    }

    // Deletes ClientEventLog rows past their stamped ExpireAt (client/browser observability, §8.27). Same
    // batched, MaxSweepBatchesPerTick-capped shape as the endpoint call-log sweep.
    internal async Task<int> CleanupExpiredClientEventLogsAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var ids = await _context.Set<ClientEventLog>()
                .Where(x => x.ExpireAt != null)
                .Where(x => x.ExpireAt < now)
                .Select(x => x.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (ids.Count == 0)
            {
                break;
            }

            total += await _context.Set<ClientEventLog>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            if (ids.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // Global count cap for ClientEventLog: keep at most N rows per application, deleting the oldest by
    // Timestamp beyond the cap — bounds the browser firehose between age ticks. Distinct applications come
    // from the log itself (no client-definition table). Per-app batched delete, capped by MaxSweepBatchesPerTick.
    internal async Task<int> CleanupClientEventLogsByCountAsync(CancellationToken ct)
    {
        var cap = _configuration.ClientEventLogRetentionCount;
        if (cap is null or <= 0)
        {
            return 0;
        }

        var batchSize = _configuration.ExpirationBatchSize;
        var total = 0;

        var applications = await _context.Set<ClientEventLog>()
            .Select(x => x.Application)
            .Distinct()
            .ToListAsync(ct);

        foreach (var application in applications)
        {
            var batches = 0;

            while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
            {
                batches++;
                var count = await _context.Set<ClientEventLog>()
                    .Where(x => x.Application == application)
                    .CountAsync(ct);

                if (count <= cap.Value)
                {
                    break;
                }

                var toDelete = Math.Min(count - cap.Value, batchSize);
                var ids = await _context.Set<ClientEventLog>()
                    .Where(x => x.Application == application)
                    .OrderBy(x => x.Timestamp)
                    .ThenBy(x => x.Id)
                    .Select(x => x.Id)
                    .Take(toDelete)
                    .ToListAsync(ct);

                if (ids.Count == 0)
                {
                    break;
                }

                total += await _context.Set<ClientEventLog>()
                    .Where(x => ids.Contains(x.Id))
                    .ExecuteDeleteAsync(ct);
            }
        }

        return total;
    }

    // Deletes ErrorGroup issues past their stamped ExpireAt (error grouping, §8.29). The durable errorgroup:
    // trend Counter/Statistic survives this (§8.22). Same batched, MaxSweepBatchesPerTick-capped shape as the
    // other call-log sweeps.
    internal async Task<int> CleanupExpiredErrorGroupsAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var ids = await _context.Set<ErrorGroup>()
                .Where(x => x.ExpireAt != null)
                .Where(x => x.ExpireAt <= now)
                .Select(x => x.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (ids.Count == 0)
            {
                break;
            }

            total += await _context.Set<ErrorGroup>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            if (ids.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // Global count cap for ErrorGroup: keep at most N issues (newest by LastSeenAt), deleting the oldest beyond
    // the cap — bounds the issue table between age ticks. Global (not per-app), unlike the client-event cap.
    // Batched delete, capped by MaxSweepBatchesPerTick.
    internal async Task<int> CleanupErrorGroupsByCountAsync(CancellationToken ct)
    {
        var cap = _configuration.ErrorGroupRetentionCount;
        if (cap is null or <= 0)
        {
            return 0;
        }

        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var count = await _context.Set<ErrorGroup>().CountAsync(ct);

            if (count <= cap.Value)
            {
                break;
            }

            var toDelete = Math.Min(count - cap.Value, batchSize);
            var ids = await _context.Set<ErrorGroup>()
                .OrderBy(x => x.LastSeenAt)
                .ThenBy(x => x.Id)
                .Select(x => x.Id)
                .Take(toDelete)
                .ToListAsync(ct);

            if (ids.Count == 0)
            {
                break;
            }

            total += await _context.Set<ErrorGroup>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(ct);
        }

        return total;
    }

    // Defensive sweep of the ErrorOccurrence inbox (§8.29): the ErrorGroupAggregator drains-and-deletes these
    // every tick, so any row older than an hour means the aggregator is disabled/lagging — delete it so a stuck
    // inbox can't grow unbounded. Batched, MaxSweepBatchesPerTick-capped.
    internal async Task<int> CleanupOrphanErrorOccurrencesAsync(CancellationToken ct)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime.AddHours(-1);
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var ids = await _context.Set<ErrorOccurrence>()
                .Where(x => x.Timestamp < cutoff)
                .Select(x => x.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (ids.Count == 0)
            {
                break;
            }

            total += await _context.Set<ErrorOccurrence>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            if (ids.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // Deletes custom-metric registry rows (MetricInstrument) no process has reported for longer than the daily
    // retention: by then MetricRollup has pruned every point the row described. Never runs when daily retention is
    // null (points are kept forever, so the registry row must stay to describe them). No model guard: the entity is
    // always in the Warp model (§2.11) and mirrored by the server context (§2.14), like MetricRollup's MetricPoint.
    // Batched + MaxSweepBatchesPerTick-capped like the other sweeps.
    internal async Task<int> CleanupStaleMetricInstrumentsAsync(CancellationToken ct)
    {
        if (_configuration.DailyStatisticsRetention is not { } retention)
        {
            return 0;
        }

        var cutoff = _time.GetUtcNow().UtcDateTime - retention;
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var names = await _context.Set<MetricInstrument>()
                .Where(x => x.LastSeenAt < cutoff)
                .Select(x => x.Name)
                .Take(batchSize)
                .ToListAsync(ct);

            if (names.Count == 0)
            {
                break;
            }

            total += await _context.Set<MetricInstrument>()
                .Where(x => names.Contains(x.Name))
                .ExecuteDeleteAsync(ct);

            if (names.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // A job's rate-limit key is often per tenant or per user, so the RateLimitBucket table gained a row for every
    // key ever used and never lost one. A bucket idle for longer than any job window can be is equivalent to no
    // row at all: Fixed has rolled into a new window, Sliding's timestamps have all aged out, and a TokenBucket
    // has refilled to capacity, which is exactly how each style treats a missing row. Windows are capped at
    // RateLimitAttribute.MaxWindowSeconds (7 days) on every entry point; a day of margin covers clock skew
    // between the writers' clocks and the database's. A row whose Wait-mode cursor (NextSlotUtc) is still ahead
    // is kept regardless. Adapter buckets (warp:adapter:{name}) are left alone: one per adapter, named in code,
    // so they cannot grow, and an adapter's window has no 7-day cap. The predicate and the delete are one statement,
    // so a bucket written meanwhile cannot be caught between a read and a delete. Batched + MaxSweepBatchesPerTick-capped like
    // the other sweeps.
    internal async Task<int> CleanupStaleRateLimitBucketsAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var cutoff = now - StaleRateLimitBucketAge;
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;

            // One statement per batch, served by the index on UpdatedAt: a separate SELECT of the names would
            // read it a second time.
            var deleted = await StaleRateLimitBuckets(cutoff, now)
                .Take(batchSize)
                .ExecuteDeleteAsync(ct);
            total += deleted;

            if (deleted < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // Count cap for AdapterCallLog: keep at most N rows per adapter (per-adapter override persisted on
    // AdapterDefinition.CallLogRetentionCount, else the global AdapterCallLogRetentionCount), deleting the
    // oldest by Timestamp beyond the cap. Complements the age sweep — a hot adapter is bounded by row count
    // between age ticks. Iterates definitions (every adapter that writes logs has one), so cleanup needs no
    // access to the in-memory registry. Per-adapter batched delete, capped by MaxSweepBatchesPerTick.
    internal async Task<int> CleanupAdapterCallLogsByCountAsync(CancellationToken ct)
    {
        var globalCap = _configuration.AdapterCallLogRetentionCount;
        var batchSize = _configuration.ExpirationBatchSize;
        var total = 0;

        var definitions = await _context.Set<AdapterDefinition>()
            .Select(x => new { x.Name, x.CallLogRetentionCount })
            .ToListAsync(ct);

        foreach (var definition in definitions)
        {
            var cap = definition.CallLogRetentionCount ?? globalCap;
            if (cap is null or <= 0)
            {
                continue;
            }

            var name = definition.Name;
            var batches = 0;

            while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
            {
                batches++;
                var count = await _context.Set<AdapterCallLog>()
                    .Where(x => x.AdapterName == name)
                    .CountAsync(ct);

                if (count <= cap.Value)
                {
                    break;
                }

                var toDelete = Math.Min(count - cap.Value, batchSize);
                var ids = await _context.Set<AdapterCallLog>()
                    .Where(x => x.AdapterName == name)
                    .OrderBy(x => x.Timestamp)
                    .ThenBy(x => x.Id)
                    .Select(x => x.Id)
                    .Take(toDelete)
                    .ToListAsync(ct);

                if (ids.Count == 0)
                {
                    break;
                }

                total += await _context.Set<AdapterCallLog>()
                    .Where(x => ids.Contains(x.Id))
                    .ExecuteDeleteAsync(ct);
            }
        }

        return total;
    }

    // Deletes AdapterDefinition rows whose LastSeenAt is older than the orphan grace. Adapters run in
    // non-server processes, so there is no live-instance signal (unlike background services) — staleness
    // alone drives removal. The flusher lazily refreshes LastSeenAt while an adapter is in use, so a
    // still-active adapter stays well within the grace window. One row per adapter NAME (not per call),
    // so the single statement is bounded by registration cardinality — no id batching needed.
    internal async Task CleanupOrphanedAdapterDefinitionsAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var threshold = now.Subtract(_configuration.AdapterDefinitionOrphanGrace);

        await _context.Set<AdapterDefinition>()
            .Where(x => x.LastSeenAt < threshold)
            .ExecuteDeleteAsync(ct);
    }

    // Sweeps non-server ApplicationInstance rows whose LastHeartbeatAt is older than
    // ApplicationInstanceStaleGrace — the process died without a graceful deregister. Each reaped
    // instance gets a StaleSwept lifecycle event before removal, so the timeline records the reason it
    // vanished. Instances are low cardinality (one row per non-server process), so the batch loads full
    // entities and does the log-write + delete in ONE SaveChanges per batch (atomic — no window where a
    // StaleSwept log outlives-or-precedes its delete). Batched + MaxSweepBatchesPerTick-capped like the
    // call-log sweeps.
    internal async Task<int> CleanupStaleApplicationInstancesAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var threshold = now.Subtract(_configuration.ApplicationInstanceStaleGrace);
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var stale = await _context.Set<ApplicationInstance>()
                .Where(x => x.LastHeartbeatAt < threshold)
                .Take(batchSize)
                .ToListAsync(ct);

            if (stale.Count == 0)
            {
                break;
            }

            foreach (var instance in stale)
            {
                _context.Set<ApplicationInstanceLog>().Add(new ApplicationInstanceLog
                {
                    InstanceId = instance.Id,
                    ApplicationName = instance.ApplicationName,
                    Timestamp = now,
                    EventType = ApplicationInstanceEventType.StaleSwept,
                    ExpireAt = now.Add(_configuration.ApplicationInstanceLogRetention),
                });
            }

            _context.Set<ApplicationInstance>().RemoveRange(stale);
            await _context.SaveChangesAsync(ct);

            // Buffer one InstanceDown per reaped non-server instance (§8.25). This method runs INSIDE the
            // server-task host's lock transaction — the SaveChangesAsync above only flushes; the commit happens
            // after ExecuteAsync returns. So the events are buffered here and dispatched from OnCommittedAsync
            // (called by the host POST-COMMIT). IsServer=false — stale servers are reported by ServerCleanup.
            foreach (var instance in stale)
            {
                _pendingEvents.Add(new InstanceDownEvent
                {
                    Type = WarpEventType.InstanceDown,
                    Severity = WarpEventSeverity.Warning,
                    TimestampUtc = now,
                    MachineName = Environment.MachineName,
                    Application = WarpTelemetry.ApplicationName,
                    Message = $"Application instance {instance.Id} ({instance.ApplicationName}) went down (heartbeat lapsed, last seen {instance.LastHeartbeatAt:o}).",
                    InstanceId = instance.Id,
                    ApplicationName = instance.ApplicationName,
                    LastSeenAt = instance.LastHeartbeatAt,
                    IsServer = false,
                });
            }

            total += stale.Count;

            if (stale.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // Deletes ApplicationInstanceLog rows past their stamped ExpireAt (age sweep). Rows are stamped
    // Timestamp + ApplicationInstanceLogRetention wherever they are written (heartbeat host, server
    // registration, and the StaleSwept write above). Same batched, MaxSweepBatchesPerTick-capped shape as
    // the other call-log sweeps.
    internal async Task<int> CleanupExpiredApplicationInstanceLogsAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var ids = await _context.Set<ApplicationInstanceLog>()
                .Where(x => x.ExpireAt != null)
                .Where(x => x.ExpireAt < now)
                .Select(x => x.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (ids.Count == 0)
            {
                break;
            }

            total += await _context.Set<ApplicationInstanceLog>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            if (ids.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // Deletes ApplicationDeploy rows first seen longer than ApplicationDeployRetention ago (null = keep forever, the
    // default). Deploy history is independent of instance liveness — the instance sweeps above never touch it. The
    // newest deploy of each application + environment is kept however old: deleting it would make the next start of
    // that long-running version record a fresh "deploy". Batched + MaxSweepBatchesPerTick-capped like the other sweeps.
    internal async Task<int> CleanupExpiredApplicationDeploysAsync(CancellationToken ct)
    {
        if (_configuration.ApplicationDeployRetention is not { } retention)
        {
            return 0;
        }

        var cutoff = _time.GetUtcNow().UtcDateTime - retention;
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var ids = await _context.Set<ApplicationDeploy>()
                .Where(x => x.FirstSeenAt < cutoff)
                .Where(x => _context.Set<ApplicationDeploy>()
                    .Where(y => y.Application == x.Application)
                    .Where(y => y.Environment == x.Environment)
                    .Any(y => y.FirstSeenAt > x.FirstSeenAt))
                .Select(x => x.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (ids.Count == 0)
            {
                break;
            }

            total += await _context.Set<ApplicationDeploy>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            if (ids.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // The inbox (ReceivedMessage) past ReceivedMessageRetention, by ReceivedAt (indexed). Batched and capped by
    // MaxSweepBatchesPerTick like the other sweeps: this runs inside the host's lock transaction (§6.2.1).
    internal async Task<int> CleanupExpiredReceivedMessagesAsync(CancellationToken ct)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime - _configuration.ReceivedMessageRetention;
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var ids = await _context.Set<ReceivedMessage>()
                .Where(x => x.ReceivedAt < cutoff)
                .OrderBy(x => x.ReceivedAt)
                .Select(x => x.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (ids.Count == 0)
            {
                break;
            }

            total += await _context.Set<ReceivedMessage>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            if (ids.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // The bridge's sent list (SentMessage) past SentMessageRetention, by SentAt (indexed), in the same bounded slices.
    internal async Task<int> CleanupExpiredSentMessagesAsync(CancellationToken ct)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime - _configuration.SentMessageRetention;
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var ids = await _context.Set<SentMessage>()
                .Where(x => x.SentAt < cutoff)
                .OrderBy(x => x.SentAt)
                .Select(x => x.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (ids.Count == 0)
            {
                break;
            }

            total += await _context.Set<SentMessage>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            if (ids.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // Count cap for ApplicationInstanceLog: keep at most N rows per instance
    // (ApplicationInstanceLogRetentionCount), deleting the oldest by Timestamp beyond the cap. Complements
    // the age sweep. Distinct instances come from the log itself (soft InstanceId ref — no definition
    // table). Per-instance batched delete, capped by MaxSweepBatchesPerTick.
    internal async Task<int> CleanupApplicationInstanceLogsByCountAsync(CancellationToken ct)
    {
        var cap = _configuration.ApplicationInstanceLogRetentionCount;
        if (cap is null or <= 0)
        {
            return 0;
        }

        var batchSize = _configuration.ExpirationBatchSize;
        var total = 0;

        var instanceIds = await _context.Set<ApplicationInstanceLog>()
            .Select(x => x.InstanceId)
            .Distinct()
            .ToListAsync(ct);

        foreach (var instanceId in instanceIds)
        {
            var batches = 0;

            while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
            {
                batches++;
                var count = await _context.Set<ApplicationInstanceLog>()
                    .Where(x => x.InstanceId == instanceId)
                    .CountAsync(ct);

                if (count <= cap.Value)
                {
                    break;
                }

                var toDelete = Math.Min(count - cap.Value, batchSize);
                var ids = await _context.Set<ApplicationInstanceLog>()
                    .Where(x => x.InstanceId == instanceId)
                    .OrderBy(x => x.Timestamp)
                    .ThenBy(x => x.Id)
                    .Select(x => x.Id)
                    .Take(toDelete)
                    .ToListAsync(ct);

                if (ids.Count == 0)
                {
                    break;
                }

                total += await _context.Set<ApplicationInstanceLog>()
                    .Where(x => ids.Contains(x.Id))
                    .ExecuteDeleteAsync(ct);
            }
        }

        return total;
    }

    // Deletes settled WebhookDelivery rows past their stamped ExpireAt. Delivery rows are operational
    // history, not an audit trail (§8.2 stance) — the dispatcher stamps ExpireAt from WebhookDeliveryRetention
    // and this sweep drops anything expired. Pending deliveries are excluded: an in-flight delivery whose
    // ExpireAt elapses mid-schedule (a long backoff can outrun retention) must never vanish underneath its
    // own scheduled executor job — and so are Parked ones (8.1), which wait for their endpoint to recover and
    // would otherwise be lost silently; only Delivered/Exhausted/Cancelled rows are eligible. The WebhookDelivery table is
    // always in the schema (§2.11), like AdapterCallLog, so no model guard is needed. Attempt rows
    // (AdapterCallLog) expire independently on their own retention. A volume table (a row per send), so
    // the delete runs in ExpirationBatchSize id batches like the call-log sweep — same honest scope:
    // per-statement bounds (no lock escalation), not earlier lock release, capped by MaxSweepBatchesPerTick.
    internal async Task<int> CleanupExpiredWebhookDeliveriesAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var ids = await _context.Set<WebhookDelivery>()
                .Where(x => x.Status != WebhookDeliveryStatus.Pending)
                .Where(x => x.Status != WebhookDeliveryStatus.Parked)
                .Where(x => x.ExpireAt != null)
                .Where(x => x.ExpireAt < now)
                .Select(x => x.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            if (ids.Count == 0)
            {
                break;
            }

            total += await _context.Set<WebhookDelivery>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            if (ids.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    // Count cap for WebhookDelivery: keep at most N settled (non-Pending) rows globally
    // (WebhookDeliveryRetentionCount), deleting the oldest by CreatedAt beyond the cap. Complements the age
    // sweep. Pending and Parked deliveries are never count-trimmed — they still own live or waiting work. Batched,
    // capped by MaxSweepBatchesPerTick.
    internal async Task<int> CleanupWebhookDeliveriesByCountAsync(CancellationToken ct)
    {
        var cap = _configuration.WebhookDeliveryRetentionCount;
        if (cap is null or <= 0)
        {
            return 0;
        }

        var batchSize = _configuration.ExpirationBatchSize;
        var batches = 0;
        var total = 0;

        while (!ct.IsCancellationRequested && batches < MaxSweepBatchesPerTick)
        {
            batches++;
            var count = await _context.Set<WebhookDelivery>()
                .Where(x => x.Status != WebhookDeliveryStatus.Pending)
                .Where(x => x.Status != WebhookDeliveryStatus.Parked)
                .CountAsync(ct);

            if (count <= cap.Value)
            {
                break;
            }

            var toDelete = Math.Min(count - cap.Value, batchSize);
            var ids = await _context.Set<WebhookDelivery>()
                .Where(x => x.Status != WebhookDeliveryStatus.Pending)
                .Where(x => x.Status != WebhookDeliveryStatus.Parked)
                .OrderBy(x => x.CreatedAt)
                .ThenBy(x => x.Id)
                .Select(x => x.Id)
                .Take(toDelete)
                .ToListAsync(ct);

            if (ids.Count == 0)
            {
                break;
            }

            total += await _context.Set<WebhookDelivery>()
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(ct);
        }

        return total;
    }

    internal async Task CleanupOrphanedBackgroundServiceDefinitionsAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var threshold = now.Subtract(_configuration.BackgroundServiceDefinitionOrphanGrace);

        // Single statement so the active-Instance check and the row delete share one DB
        // snapshot — eliminates any window between SELECT and DELETE where a concurrent
        // RegisterAsync could insert an Instance row we'd miss. §5.2 forbids _context.Set<>()
        // subqueries inside .Select() projections; .Where() with .Any() is permitted. EF Core
        // 10.0.5 emits a NOT EXISTS subquery on both providers — covered by the
        // OrphanDefinitionCleanupTests_PostgreSql / _SqlServer integration tests.
        await _context.Set<BackgroundServiceDefinition>()
            .Where(x => x.LastSeenAt < threshold)
            .Where(x => !_context.Set<BackgroundServiceInstance>()
                .Any(y => y.ServiceName == x.Name))
            .ExecuteDeleteAsync(ct);
    }

    private IQueryable<RateLimitBucket> StaleRateLimitBuckets(DateTime cutoff, DateTime now)
        => _context.Set<RateLimitBucket>()
            .Where(x => x.UpdatedAt < cutoff)
            .Where(x => x.NextSlotUtc == null || x.NextSlotUtc <= now)
            .Where(x => !x.Name.StartsWith(AdapterSharedPolicy.BucketKeyPrefix));
}
