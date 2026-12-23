using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Notifications;

namespace Warp.Worker;

/// <summary>
/// Batch-fetches jobs from the database and distributes them to worker slots via a channel.
/// One dispatcher per worker group. Workers execute handlers and complete jobs individually.
/// </summary>
internal sealed class WarpDispatcher<TContext> : BackgroundService
    where TContext : DbContext
{
    // Where each queue's next claim starts reading the claim index (rule 6.16). Only the claim loop touches it.
    private const int MaxSettleYields = 8;

    private readonly ClaimWatermark _claimWatermark = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<WarpDispatcher<TContext>> _logger;
    private readonly WorkerGroupConfiguration _groupConfiguration;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<Job> _jobChannel;
    private readonly DispatcherWorkerAvailability _availability;
    private readonly PauseStateHolder _pauseStateHolder;
    private readonly Guid _workerGroupId;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly IDisposable _registration;
    private readonly ServerTaskSignals<TContext> _signals;
    private readonly IWarpNotificationTransport _notificationTransport;

    public WarpDispatcher(
        IServiceScopeFactory scopeFactory,
        ILogger<WarpDispatcher<TContext>> logger,
        IOptions<WarpServerConfiguration> configuration,
        WorkerGroupConfiguration groupConfiguration,
        TimeProvider timeProvider,
        PauseStateHolder pauseStateHolder,
        Guid workerGroupId,
        DispatcherRegistry registry,
        ServerTaskSignals<TContext> signals,
        IWarpNotificationTransport notificationTransport)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _groupConfiguration = groupConfiguration;
        _timeProvider = timeProvider;
        _pauseStateHolder = pauseStateHolder;
        _workerGroupId = workerGroupId;
        DiagnosticsTag = DispatcherDiagnostics.GroupTag(workerGroupId);

        // Null means no prefetch (8.0; it meant WorkerCount before): a prefetched job is Processing on this
        // server, so it would wait behind the local workers while another server's workers idle.
        var prefetchCount = Math.Max(0, groupConfiguration.PrefetchCount ?? 0);
        _availability = new DispatcherWorkerAvailability(groupConfiguration.WorkerCount, prefetchCount);

        // The buffer must be able to hold everything a claim may produce: one job per worker slot
        // plus the configured prefetch depth — the same ceiling the availability counter enforces.
        _jobChannel = Channel.CreateBounded<Job>(new BoundedChannelOptions(_availability.Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
        });

        // Registered with the group's queues: a push for a queue this group does not claim must not send
        // it to claim (with several groups, a wake-all cost every enqueue an empty claim in each other group).
        _registration = registry.Register(_signal, groupConfiguration.Queues);
        _signals = signals;
        _notificationTransport = notificationTransport;
    }

    public ChannelReader<Job> JobReader => _jobChannel.Reader;

    public DispatcherWorkerAvailability Availability => _availability;

    // The group's tag on the opt-in timings (DispatcherDiagnostics), shared with its workers and flusher.
    internal KeyValuePair<string, object?> DiagnosticsTag { get; }

    public override void Dispose()
    {
        // _signal is deliberately not disposed. A SemaphoreSlim disposed while a WaitAsync on it is ending (its token
        // cancelled, its timeout passed) can leave that wait pending forever, and the claim loop with it. It holds
        // nothing to free unless its AvailableWaitHandle is read, which nothing does.
        _availability.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var floor = _groupConfiguration.PollingInterval;
        var max = _groupConfiguration.MaxPollingInterval;
        var factor = _groupConfiguration.PollingIntervalFactor;
        var currentDelay = floor;

        // Same in-process wake as the bare WarpWorker (rule 2.9): a Publisher, MessageRouter or
        // ScheduledJobActivation commit on THIS server fires JobEnqueued, which must cut the backoff
        // short. The registry above only carries the cross-process wake from DB push, so without this
        // a dispatcher without UseDatabasePush() sat out its backoff — up to MaxPollingInterval —
        // before seeing work enqueued in its own process. The dispatcher benchmarks measured it:
        // ~21 s to drain 1,000 jobs against ~2.3 s single-worker. Same lock-guarded release as
        // WarpWorker, so a burst of signals leaves at most one pending wake. Scoped to this group's
        // queues, like the registry: an enqueue elsewhere would only buy an empty claim.
        var signalLock = new Lock();
        using var subscription = _signals.SubscribeJobEnqueued(_groupConfiguration.Queues, () =>
        {
            lock (signalLock)
            {
                if (_signal.CurrentCount == 0)
                {
                    _signal.Release();
                }
            }
        });

        // Cleanup MUST run even if an unexpected exception escapes the loop body — the channel
        // writer must be completed so DispatcherWorkers waiting on WaitToReadAsync can exit.
        // A leaked exception that skipped this would block IHost.StopAsync until ShutdownTimeout
        // (default 30s) fires, masking the real failure.
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (_pauseStateHolder.IsPaused(_workerGroupId))
                    {
                        // A paused group claims nothing: the jobs it still runs are its last for now, so
                        // their completions are written as soon as the group has none left (rule 6.13).
                        _availability.ClaimEnded(drained: true);
                        currentDelay = floor;
                        await _signal.WaitAsync(floor, stoppingToken);
                        continue;
                    }

                    var result = await FetchAndDistribute(stoppingToken);
                    if (result == FetchResult.Empty)
                    {
                        currentDelay = PollingBackoff.Next(currentDelay, floor, max, factor);
                        await _signal.WaitAsync(currentDelay, stoppingToken);
                        continue;
                    }

                    if (result == FetchResult.Fetched)
                    {
                        // Real work happened — reset the idle backoff. ChannelFull is not evidence
                        // of work done (workers are saturated), so leave currentDelay alone; the
                        // 10ms wait inside FetchAndDistribute is the channel-full throttle.
                        currentDelay = floor;
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Exception is a transient signal, not an idle-queue signal — do not compound
                    // the polling backoff. A single floor delay keeps the dispatcher responsive
                    // after recovery instead of sitting at MaxPollingInterval for 30s. The wait is
                    // wrapped in its own try/catch so an OCE during shutdown doesn't escape and
                    // skip the writer cleanup below.
                    _logger.LogError(ex, "Dispatcher fetch failed");
                    try
                    {
                        await Task.Delay(floor, stoppingToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            _jobChannel.Writer.Complete();
            _registration.Dispose();
        }
    }

    private async Task<FetchResult> FetchAndDistribute(CancellationToken ct)
    {
        // Size the claim to the capacity that is genuinely free: worker slots plus the configured
        // prefetch depth, minus everything this group already holds. One interlocked read, no extra
        // DB work (§0.2/§6.1). See DispatcherWorkerAvailability for why this is a single outstanding
        // counter rather than idle-workers-plus-channel-space.
        var available = _availability.Available;
        if (available <= 0)
        {
            // Wait for a worker to free a slot instead of polling (rule 6.19): with quick jobs the workers
            // empty the group's buffer in about a millisecond, and a 10 ms sleep here left them idle for
            // the rest of it, which capped one server at ~20 jobs per ~10 ms. The timeout is a backstop.
            await _availability.WaitForFreeSlotAsync(TimeSpan.FromSeconds(1), ct);
            return FetchResult.ChannelFull;
        }

        // Let slots that quick jobs are freeing right now come back first, so one claim covers all of them
        // rather than the first one or two (each claim is a round trip). A handler that holds its slot ends
        // the wait at the first yield that frees nothing.
        available = await SettleAsync(available);

        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        var sqlQueries = scope.ServiceProvider.GetRequiredService<IWarpSqlQueries<TContext>>();

        // The claimed rows are not tracked (rule 6.20): this scope ends as soon as they are handed over,
        // and nothing writes them back through EF (completions go through the set-based statement, the
        // ownership renewal and the unclaim through ExecuteUpdate on scopes of their own). Tracking them
        // cost an identity-map entry and a snapshot per row on every claim.
        context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var timed = DispatcherDiagnostics.ClaimDuration.Enabled;
        var claimStart = 0L;
        if (timed)
        {
            claimStart = Stopwatch.GetTimestamp();
            if (_availability.TakeFreedAt() is var freedAt && freedAt != 0)
            {
                DispatcherDiagnostics.FreeSlotWait.Record(DispatcherDiagnostics.Since(freedAt), DiagnosticsTag);
            }
        }

        // Atomic batch claim. One round-trip, no SELECT→UPDATE window — returns up to
        // `available` rows already transitioned to Processing. Workers across servers get
        // distinct rows via FOR UPDATE SKIP LOCKED (PG) / ROWLOCK+UPDLOCK+READPAST (MSSQL)
        // in the claim subquery.
        // Mutex enforcement runs inside the handler pipeline (MutexPipelineBehavior) — same
        // as before; it short-circuits to Deleted if the concurrency key is held.
        // A stop ends the claim only where nothing it committed is lost (the provider's contract, rule 6.9): the rows it
        // returns are known, and the stop is handled below, where the hand-over is cancelled and the undelivered rows
        // are unclaimed.
        var jobs = await sqlQueries.ClaimEnqueuedJobsAsync(
            context,
            _groupConfiguration.Queues,
            _workerGroupId,
            now,
            available,
            _claimWatermark,
            ct);

        if (timed)
        {
            DispatcherDiagnostics.ClaimDuration.Record(DispatcherDiagnostics.Since(claimStart), DiagnosticsTag);
            DispatcherDiagnostics.ClaimSize.Record(jobs.Count, DiagnosticsTag);
        }

        // On its own switch, like the worker's pickup that removes each entry: tied to the claim timings
        // here and to worker-busy there, a listener on channel-wait alone recorded nothing or leaked.
        if (DispatcherDiagnostics.ChannelWait.Enabled)
        {
            var claimedAt = Stopwatch.GetTimestamp();
            foreach (var job in jobs)
            {
                DispatcherDiagnostics.ClaimedAt[job.Id] = claimedAt;
            }
        }

        if (jobs.Count == 0)
        {
            _availability.ClaimEnded(drained: true);

            return FetchResult.Empty;
        }

        // Book the claim against capacity the moment the rows are committed as Processing — before
        // they reach the channel, so the next iteration cannot see these slots as free. Each job's
        // slot is released exactly once: by the worker that finishes it, or below for a job we
        // claimed but could not hand over.
        _availability.Reserve(jobs.Count);

        // After the reservation, so a short claim's own jobs keep the group from reading as idle until they
        // finish. A full claim means the queue may hold more: the group is busy, and its completions wait
        // for the batch-size and interval triggers instead of being written once per claim (rule 6.13).
        _availability.ClaimEnded(drained: jobs.Count < available);

        // The atomic claim already committed State=Processing for every row in `jobs`. Delivering
        // them to the channel is a separate, interruptible phase: each WriteAsync is an await
        // point where a shutdown-triggered cancellation can fire. If we don't recover,
        // claimed-but-undelivered rows stay as Processing orphans until StaleJobRecovery finds
        // them. The try/catch here restores undelivered rows back to Enqueued so shutdown leaves
        // the DB in a clean state.
        // The "Processing" JobLog is intentionally NOT written here — it's written by the
        // receiving worker in MarkWorkerOwnership after channel delivery succeeds. Writing it
        // here would leave orphan log rows for jobs whose channel-write got cancelled
        // (the row reverts to Enqueued via UnclaimUndelivered, but a "Processing" log would
        // remain). Writing it on the worker side keeps the JobLog accurate and lets us tag it
        // with the specific WorkerId, matching single-worker-mode semantics.
        var delivered = 0;
        try
        {
            foreach (var job in jobs)
            {
                await _jobChannel.Writer.WriteAsync(job, ct);
                delivered++;
            }
        }
        catch
        {
            if (delivered < jobs.Count)
            {
                // These never reached a worker, so no worker will release them.
                _availability.Release(jobs.Count - delivered);
                await UnclaimUndelivered(jobs, delivered);
            }

            throw;
        }

        return FetchResult.Fetched;
    }

    // Yields while the group's free capacity keeps growing, at most MaxSettleYields times.
    private async Task<int> SettleAsync(int available)
    {
        for (var i = 0; i < MaxSettleYields && available < _availability.Capacity; i++)
        {
            await Task.Yield();
            var now = _availability.Available;
            if (now <= available)
            {
                break;
            }

            available = now;
        }

        return available;
    }

    /// <summary>
    /// Flips the tail of <paramref name="jobs"/> (rows starting at index <paramref name="delivered"/>)
    /// back to <see cref="State.Enqueued"/> in the DB, clearing the claim stamp. Used when delivery
    /// to the channel is interrupted — most commonly by shutdown cancellation — so the rows don't
    /// linger as Processing orphans. Uses a fresh scope + <see cref="CancellationToken.None"/> so
    /// the cleanup is never itself cancelled.
    /// </summary>
    private async Task UnclaimUndelivered(List<Job> jobs, int delivered)
    {
        int unclaimed;
        try
        {
            var undeliveredIds = jobs.Skip(delivered).Select(j => j.Id).ToArray();
            using var cleanupScope = _scopeFactory.CreateScope();
            var cleanupContext = cleanupScope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

            // Only rows this claim still holds: one taken back by stale recovery (and maybe claimed again) has another
            // run id, or none, and is left as it is. Still Processing under this dispatcher's worker id too: an older
            // server in a rolling deploy can recover a row, and claim it again, without changing its run id. A row that
            // matches nothing is not an error.
            var undeliveredRuns = jobs.Skip(delivered).Select(j => j.RunId).ToArray();
            unclaimed = await cleanupContext.Set<Job>()
                .Where(x => undeliveredIds.Contains(x.Id))
                .Where(x => undeliveredRuns.Contains(x.RunId))
                .Where(x => x.CurrentState == State.Processing)
                .Where(x => x.CurrentWorkerId == _workerGroupId)
                .ExecuteUpdateAsync(
                    x => x
                        .SetProperty(p => p.CurrentState, State.Enqueued)
                        .SetProperty(p => p.CurrentWorkerId, (Guid?)null)
                        .SetProperty(p => p.LastKeepAlive, (DateTime?)null)
                        .SetProperty(p => p.RunId, (Guid?)null),
                    CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Cleanup failure is not fatal — StaleJobRecovery will still recover the orphaned
            // Processing rows on its normal cadence. Log loudly because it means the DB was in
            // a bad state (connection lost, timeout) exactly when we needed it.
            _logger.LogError(ex, "Failed to un-claim {Count} undelivered jobs; StaleJobRecovery will recover", jobs.Count - delivered);

            return;
        }

        if (unclaimed > 0)
        {
            await AnnounceUnclaimed(jobs, delivered);
        }
    }

    // A row modified into Enqueued is announced by its writer (rule 6.3), or it waits out another server's backoff, up to
    // MaxPollingInterval. One wake per queue the undelivered jobs came from: a row recovery took back is not told apart
    // (that would need the statement to return its rows), and its queue gets a wake it does not need. Only a stopping
    // host's cancelled hand-over gets here, so nothing is added to the claim; never through the stopping token.
    private async Task AnnounceUnclaimed(List<Job> jobs, int delivered)
    {
        try
        {
            var announcements = jobs
                .Skip(delivered)
                .Select(x => NeverStartedHandBack.Announcement(x))
                .DistinctBy(x => x.Queue, StringComparer.Ordinal)
                .ToList();
            await NotificationDispatch.DispatchAsync(announcements, _signals, _notificationTransport, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The rows are back on their queues; without the wake they wait for the next poll, as before.
            _logger.LogWarning(ex, "Could not announce {Count} jobs put back on their queues", jobs.Count - delivered);
        }
    }

    private enum FetchResult
    {
        Empty,
        Fetched,
        ChannelFull,
    }
}
