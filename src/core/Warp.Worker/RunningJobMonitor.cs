using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Enums;
using Warp.Core.Logging;

namespace Warp.Worker;

/// <summary>
/// Watches every job a worker group is running, in one loop (rule 6.14): flushes their handler logs
/// and progress rows, renews their keep-alive and finds the ones a user asked to cancel.
/// <para>
/// Each running job used to have a monitor of its own, so a group running N long jobs sent N
/// keep-alive updates and N cancellation reads every <c>CancellationCheckInterval</c>, plus a save per
/// job per <c>LogFlushInterval</c> for any that logged. Here it is one statement per check for the
/// whole group, renewing every job and returning the ones flagged for cancellation, and one save per
/// flush for all the logs.
/// </para>
/// <para>
/// The loop runs only while something is registered: it starts with the first job and ends when the
/// last one leaves, so an idle group costs nothing.
/// </para>
/// <para>
/// A row a tick has taken is the monitor's to write, for good. It never goes back to the job: a save that
/// threw may still have committed, and a completion that carried such a row again failed on its key, which
/// left a job whose handler had succeeded to be recovered and run twice. So later ticks try a failed save
/// again, and the host waits for the tick in flight when it stops (<see cref="StopAsync"/>). The one exception is a
/// run the renewal finds taken over (<see cref="IWatchedJob.TakenOver"/>): its job is another run's now, and what
/// was taken from it and not yet written is dropped.
/// </para>
/// </summary>
internal sealed class RunningJobMonitor
{
    // How often the rows of jobs that have finished are tried again before they are given up: rows the
    // database will never take must not keep the loop of an idle group running.
    private const int MaxRetries = 5;

    // The host's token may already have fired while the workers stopped, so the last write has a budget of
    // its own, as the completion flusher's final flush does.
    private const int StopBudgetSeconds = 5;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly RenewRunningJobs _renew;
    private readonly TimeSpan _tick;
    private readonly TimeSpan _renewEvery;
    private readonly Lock _gate = new();

    // Per run, not per job: a group can run a job again (taken back by StaleJobRecovery, claimed again) while the
    // earlier run's handler still runs, and each run is renewed, flushed and cancelled on its own.
    private readonly Dictionary<(Guid JobId, Guid? RunId), Entry> _entries = [];

    // Rows whose save failed, one element per job. Only the loop touches them.
    private readonly List<UnwrittenLogs> _unwritten = [];
    private readonly TaskCompletionSource _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _loop;
    private TimeSpan _sinceRenewal;

    // Numbers registrations in order, under _gate: of two runs of one job, the later is the one with the larger number
    // (a clock reading can tie).
    private long _registrations;

    // Handlers running now: one per registration until the worker disposes it. Not the entries: the monitor stops
    // watching a job it has cancelled (it leaves _entries then), while its handler may still run (#560).
    private int _running;

    public RunningJobMonitor(
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        WarpServerConfiguration configuration,
        RenewRunningJobs renew,
        ILogger logger)
    {
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _renew = renew;
        _logger = logger;
        _renewEvery = configuration.CancellationCheckInterval;
        _tick = TickFor(configuration);
    }

    /// <summary>
    /// Renews the keep-alive of the given runs' jobs, stamping each with its worker, and returns the ones
    /// whose cancellation was requested, each with the mode its row carries, and the ones whose row is no longer
    /// the run's, which it leaves alone (<see cref="JobRunOwner"/>). Supplied by the provider
    /// (<c>IWarpSqlQueries.RenewRunningJobsAndReportAsync</c>).
    /// </summary>
    public delegate Task<RunningJobRenewal> RenewRunningJobs(
        DbContext context,
        IReadOnlyList<JobRunOwner> runs,
        DateTime now,
        CancellationToken ct);

    /// <summary>A job this monitor watches, as its worker holds it.</summary>
    public interface IWatchedJob : IDisposable
    {
        /// <summary>
        /// What this monitor was asked for when it cancelled the job's token: <c>Graceful</c> for a delete,
        /// <c>GracefulFail</c> for a cancel. <c>None</c> while it has not cancelled it. Set before the token
        /// is cancelled, so a worker that sees its token cancelled reads the mode that cancelled it.
        /// </summary>
        CancellationMode RequestedCancellation { get; }

        /// <summary>
        /// Whether this monitor cancelled the job's token because its row is no longer this run's: taken back by
        /// <c>StaleJobRecovery</c> (and maybe claimed again) while the handler ran (#576). The attempt then ends
        /// without a write: the job belongs to another run. Set before the token is cancelled, as
        /// <see cref="RequestedCancellation"/> is, which stays <c>None</c>.
        /// </summary>
        bool TakenOver { get; }

        /// <summary>
        /// The newest keep-alive this run knows the job's row holds: the claim's, then each renewal of it this monitor
        /// sent and the database accepted. A renewal that failed leaves it as it was. The worker reads it when it lets go
        /// of the job, to know how long its finalizing write may still be retried (<c>FinalizingWriteRetry.RetryUntil</c>).
        /// </summary>
        DateTime? LastKeepAlive { get; }
    }

    /// <summary>How often the loop of a monitor built with <paramref name="configuration"/> ticks while it runs.</summary>
    public static TimeSpan TickFor(WarpServerConfiguration configuration) =>
        configuration.LogFlushInterval < configuration.CancellationCheckInterval
            ? configuration.LogFlushInterval
            : configuration.CancellationCheckInterval;

    /// <summary>
    /// Whether the loop is running: a job of this group is running, or one was moments ago (up to two ticks),
    /// or rows of a finished one are still being written. The loop starts with the first job and lives at least
    /// one tick (<see cref="TickFor"/>), so a reader that looks at least twice per tick sees every job, however
    /// short. A read only: nothing on the job's path changes for it.
    /// </summary>
    public bool IsWatching => Volatile.Read(ref _loop) != null;

    /// <summary>
    /// How many of this group's jobs have a handler running now: counted from the job's registration, just before
    /// its handler starts, until its worker disposes the registration, when the handler has returned and before its
    /// completion is written. A job this monitor has cancelled stays counted (it is no longer renewed or flushed) until
    /// its handler returns. So, unlike the job table's <c>Processing</c> rows, this never counts a finished job waiting
    /// for its completion batch or a prefetched job no worker has started. Read by the heartbeat (#560).
    /// </summary>
    public int RunningCount => Volatile.Read(ref _running);

    /// <summary>
    /// Starts watching a job. Dispose the result when the job's handler has returned, before its
    /// finalizing write: from then on the job is neither renewed nor flushed by this monitor.
    /// </summary>
    public IWatchedJob Register(
        JobRunOwner run,
        JobLogCollector logs,
        JobProgressCollector progress,
        DeferredJobLog processingLog,
        CancellationTokenSource jobCts,
        CancellationToken stoppingToken) =>
        Register(run, logs, progress, processingLog, jobCts, null, stoppingToken);

    /// <summary>
    /// Starts watching a job whose row holds <paramref name="keepAlive"/> when its run starts: a newer keep-alive than
    /// its claim wrote (<see cref="JobRunOwner.ClaimedKeepAlive"/>, used when it is null).
    /// </summary>
    public IWatchedJob Register(
        JobRunOwner run,
        JobLogCollector logs,
        JobProgressCollector progress,
        DeferredJobLog processingLog,
        CancellationTokenSource jobCts,
        DateTime? keepAlive,
        CancellationToken stoppingToken)
    {
        var entry = new Entry(this, run, logs, progress, processingLog, jobCts, _timeProvider.GetTimestamp(), keepAlive ?? run.ClaimedKeepAlive, stoppingToken);
        Interlocked.Increment(ref _running);
        lock (_gate)
        {
            entry.Registration = ++_registrations;
            _entries[entry.Key] = entry;
            if (_loop == null && !_stopping.Task.IsCompleted)
            {
                _sinceRenewal = TimeSpan.Zero;
                _loop = Task.Run(RunAsync, CancellationToken.None);
            }
        }

        return entry;
    }

    /// <summary>
    /// Ends the loop once the tick in flight, if any, has written what it took, with one last try for rows
    /// an earlier tick could not write. Called once every worker of the group has stopped.
    /// </summary>
    public async Task StopAsync()
    {
        Task? loop;
        lock (_gate)
        {
            _stopping.TrySetResult();
            loop = _loop;
        }

        if (loop == null)
        {
            return;
        }

        try
        {
            await loop.WaitAsync(TimeSpan.FromSeconds(StopBudgetSeconds), CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("The running-job monitor was still writing job logs {seconds}s into shutdown; they may be lost", StopBudgetSeconds);
        }
    }

    private void Remove(Entry entry)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
            {
                _entries.Remove(entry.Key);
            }
        }
    }

    private async Task RunAsync()
    {
        while (true)
        {
            await Task.WhenAny(Task.Delay(_tick, CancellationToken.None), _stopping.Task).ConfigureAwait(false);
            if (_stopping.Task.IsCompleted)
            {
                await RetryUnwrittenAsync(last: true).ConfigureAwait(false);

                return;
            }

            Entry[] running;
            lock (_gate)
            {
                if (_entries.Count == 0 && _unwritten.Count == 0)
                {
                    _loop = null;

                    return;
                }

                // A worker whose host is stopping no longer has its job watched, as when each job's
                // monitor ended with the worker's stopping token.
                running = [.. _entries.Values.Where(x => !x.StoppingToken.IsCancellationRequested)];
            }

            _sinceRenewal += _tick;
            var renew = _sinceRenewal >= _renewEvery;
            if (renew)
            {
                _sinceRenewal = TimeSpan.Zero;
            }

            try
            {
                await TickAsync(running, renew).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Anything the tick does not handle itself (creating the scope or the context) must not end
                // the loop: it would stay registered as running, so the group's jobs would get no more
                // keep-alives and long ones would be taken back by StaleJobRecovery while they ran.
                _logger.LogWarning(e, "Running-job monitor tick failed; the next tick retries");
            }

            // After the tick, so a database that is slow to fail them does not hold up this tick's renewal.
            await RetryUnwrittenAsync(last: false).ConfigureAwait(false);
        }
    }

    private async Task TickAsync(Entry[] running, bool renew)
    {
        // Taken per entry under its own lock, so a job whose worker has let go (Dispose) gives up nothing.
        var taken = new List<Taken>(running.Length);
        var logs = new List<JobLog>();
        var watched = new List<Entry>(running.Length);
        foreach (var entry in running)
        {
            if (entry.TryTake(_timeProvider.GetElapsedTime(entry.StartedAt) >= _tick) is not { } rows)
            {
                continue;
            }

            watched.Add(entry);
            if (rows.Count > 0)
            {
                taken.Add(new Taken(entry, rows));
                logs.AddRange(rows);
            }
        }

        if (watched.Count == 0 || (!renew && logs.Count == 0))
        {
            return;
        }

        RunningJobRenewal? renewal = null;
        List<Entry> lost = [];
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
            if (renew)
            {
                var renewedAt = _timeProvider.GetUtcNow().UtcDateTime;
                renewal = await RenewAsync(context, watched, renewedAt).ConfigureAwait(false);
                lost = NotRenewed(renewal, watched);
                Renewed(renewal, watched, lost, renewedAt);
                CancelTakenOver(lost);

                // A run marked taken over is another run's job now: what was taken from it is not written. One its
                // worker let go of first is not marked, and its rows are (rule 6.14).
                if (taken.RemoveAll(x => x.Entry.TakenOver) > 0)
                {
                    logs = [.. taken.SelectMany(x => x.Rows)];
                }
            }

            if (logs.Count > 0)
            {
                context.Set<JobLog>().AddRange(logs);
                await context.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);

                // Written: a failure from here on (the scope's disposal) is not a failed save.
                taken.Clear();
            }
        }
        catch (Exception e) when (taken.Count > 0)
        {
            // Everything after the rows were taken is inside the try, creating the scope included.
            taken.ForEach(KeepUnwritten);
            _logger.LogWarning(e, "Failed to write the logs of {count} running jobs; the monitor tries them again", taken.Count);
        }

        if (renewal == null)
        {
            return;
        }

        // Whether or not the logs were saved. Not awaited: CancelAsync returns only once the job token's
        // callbacks have run, and a handler's callback that blocks would hold the whole group's tick. Only an
        // entry this renewal was sent for: a job of the same id registered since is another run. Of two runs of the
        // job, the one the renewal renewed (the other is lost when the provider names runs), else the latest
        // registered, as when a job had one watch. One whose worker let go in the meantime is not cancelled
        // (Entry.CancelAsync).
        foreach (var cancellation in renewal.Cancellations)
        {
            if (Latest(watched.Where(x => x.JobId == cancellation.JobId && !lost.Contains(x))) is not { } entry)
            {
                continue;
            }

            _logger.LogInformation("Job {jobId} cancellation requested, cancelling handler", entry.JobId);
            _ = CancelAsync(entry, cancellation.Mode, takenOver: false);
        }
    }

    // The entries this renewal was sent for whose row it left alone. By run when the provider names runs, so of two
    // runs of one job only the one no longer holding the row. From a provider that names jobs only, a job's id is not
    // taken as evidence against every watch it has. Only its latest registration is taken, as when a job had one
    // watch, and a later renewal names an older run of it on its own.
    private static List<Entry> NotRenewed(RunningJobRenewal? renewal, List<Entry> watched)
    {
        // A reported run is matched by its job and run id, the key the watches are kept by: a provider need not echo the
        // worker or the claim's stamp back.
        if (renewal?.NotRenewedRuns is { } runs)
        {
            if (runs.Count == 0)
            {
                return [];
            }

            var keys = runs.Select(x => (x.JobId, x.RunId)).ToHashSet();

            return watched.FindAll(x => keys.Contains(x.Key));
        }

        if (renewal?.NotRenewed is not { Count: > 0 } ids)
        {
            return [];
        }

        return
        [
            .. watched
                .Where(x => ids.Contains(x.JobId))
                .GroupBy(x => x.JobId)
                .Select(x => x.MaxBy(y => y.Registration)!),
        ];
    }

    private static Entry? Latest(IEnumerable<Entry> entries) => entries.MaxBy(x => x.Registration);

    // Entries whose row the renewal left alone because it is no longer the run's: StaleJobRecovery took the job
    // back while its handler ran (and maybe this group claimed it again, as another run), and its writes would be
    // refused anyway (#576). The handler is stopped at once, before the tick's save, which a slow database would
    // otherwise hold up; not awaited, and a throwing token callback ends in CancelAsync's catch. Only entries this
    // renewal was sent for: a job of the same id registered since is another run. One whose worker let go meanwhile is
    // not cancelled (Entry.CancelAsync): its rows are written as any taken rows are (rule 6.14). The others are marked
    // before this returns (Entry.CancelAsync marks before its first await), so the tick drops their rows.
    private void CancelTakenOver(List<Entry> lost)
    {
        foreach (var entry in lost)
        {
            _logger.LogDebug("Job {jobId} is no longer this run's: it was taken back while its handler ran; cancelling the handler", entry.JobId);
            _ = CancelAsync(entry, CancellationMode.None, takenOver: true);
        }
    }

    // The keep-alive each entry the renewal renewed now holds. A provider that does not name the jobs it left alone
    // (NotRenewed null) is read as having renewed every one: a job taken over meanwhile has its later writes refused by
    // the run id, so this only lets its worker retry a little longer.
    private static void Renewed(RunningJobRenewal? renewal, List<Entry> watched, List<Entry> lost, DateTime renewedAt)
    {
        if (renewal is null)
        {
            return;
        }

        // By run (NotRenewedRuns): of two runs of one job, the one the renewal left alone is not stamped, the other is.
        // Without run results, no watch of a job NotRenewed names is stamped: no run of it was renewed, though only the
        // latest is taken as lost (NotRenewed above), and a finalizing write's retry bound must rest on an accepted one.
        var unrenewedJobs = renewal.NotRenewedRuns is null ? renewal.NotRenewed : null;
        foreach (var entry in watched.Where(x => !lost.Contains(x) && unrenewedJobs?.Contains(x.JobId) != true))
        {
            entry.KeepAliveRenewed(renewedAt);
        }
    }

    // Null when the renewal failed: a renewal that did not run reports nothing, never a job as not renewed.
    private async Task<RunningJobRenewal?> RenewAsync(DbContext context, List<Entry> watched, DateTime now)
    {
        // In id order, as the completion writes them, so the two never lock rows the opposite way round.
        var ordered = watched.OrderBy(x => x.JobId).ToArray();
        try
        {
            return await _renew(context, [.. ordered.Select(x => x.Run)], now, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The next check renews again; a missed renewal costs nothing until InvisibilityTimeout.
            _logger.LogWarning(e, "Failed to renew the keep-alive of {count} running jobs", ordered.Length);

            return null;
        }
    }

    private void KeepUnwritten(Taken taken)
    {
        var logs = _unwritten.Find(x => ReferenceEquals(x.Entry, taken.Entry));
        if (logs == null)
        {
            logs = new UnwrittenLogs(taken.Entry);
            _unwritten.Add(logs);
        }

        logs.Rows.AddRange(taken.Rows);
    }

    // Each job's rows on their own, so ones the database keeps refusing fail alone. Stops at the first
    // failure: the database is most likely down, and the group's next renewal must not wait for every one of
    // them to time out. The ones that failed go to the back, so they do not hold up the others' next try.
    private async Task RetryUnwrittenAsync(bool last)
    {
        while (_unwritten.Count > 0)
        {
            var logs = _unwritten[0];
            _unwritten.RemoveAt(0);

            // Its run was found taken over since: the job is another run's now, and these rows are not written.
            if (logs.Entry.TakenOver)
            {
                continue;
            }

            try
            {
                await WriteMissingAsync(logs).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                if (last)
                {
                    _logger.LogWarning(e, "Could not write {count} job log rows before shutdown; they may be lost", logs.Rows.Count + _unwritten.Sum(x => x.Rows.Count));

                    return;
                }

                // Rows of a job that still runs are kept for as long as it does.
                if (logs.Entry.IsReleased && ++logs.Retries >= MaxRetries)
                {
                    _logger.LogWarning(e, "Could not write {count} log rows of finished job {jobId} after {retries} retries; they may be lost", logs.Rows.Count, logs.Entry.JobId, logs.Retries);

                    return;
                }

                _unwritten.Add(logs);

                return;
            }
        }
    }

    // The save that failed may have committed all the same (the connection dropped before the acknowledgement
    // arrived), so only the rows that are not there yet are inserted. One that commits between the read and
    // the insert fails this try on its key, and the next try finds it.
    private async Task WriteMissingAsync(UnwrittenLogs logs)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        var jobId = logs.Entry.JobId;
        var ids = logs.Rows.ConvertAll(x => x.Id);
        var written = await context.Set<JobLog>()
            .Where(x => x.JobId == jobId)
            .Where(x => ids.Contains(x.Id))
            .Select(x => x.Id)
            .ToHashSetAsync(CancellationToken.None)
            .ConfigureAwait(false);
        context.Set<JobLog>().AddRange(logs.Rows.FindAll(x => !written.Contains(x.Id)));
        await context.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task CancelAsync(Entry entry, CancellationMode mode, bool takenOver)
    {
        try
        {
            await entry.CancelAsync(mode, takenOver).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Cancelling job {jobId} failed", entry.JobId);
        }
    }

    private sealed class UnwrittenLogs
    {
        public UnwrittenLogs(Entry entry) => Entry = entry;

        public Entry Entry { get; }

        public List<JobLog> Rows { get; } = [];

        public int Retries { get; set; }
    }

    // What one tick took from one running job.
    private sealed record Taken(Entry Entry, List<JobLog> Rows);

    private sealed class Entry : IWatchedJob
    {
        private readonly RunningJobMonitor _owner;
        private readonly CancellationTokenSource _jobCts;
        private readonly Lock _gate = new();
        private bool _released;
        private bool _disposed;
        private int _requestedCancellation;
        private bool _takenOver;
        private long _lastKeepAlive;

        public Entry(
            RunningJobMonitor owner,
            JobRunOwner run,
            JobLogCollector logs,
            JobProgressCollector progress,
            DeferredJobLog processingLog,
            CancellationTokenSource jobCts,
            long startedAt,
            DateTime? keepAlive,
            CancellationToken stoppingToken)
        {
            _owner = owner;
            _lastKeepAlive = keepAlive?.Ticks ?? 0;
            Run = run;
            Logs = logs;
            Progress = progress;
            ProcessingLog = processingLog;
            _jobCts = jobCts;
            StoppingToken = stoppingToken;
            StartedAt = startedAt;
        }

        public JobRunOwner Run { get; }

        public Guid JobId => Run.JobId;

        public (Guid JobId, Guid? RunId) Key => (Run.JobId, Run.RunId);

        public JobLogCollector Logs { get; }

        public JobProgressCollector Progress { get; }

        public DeferredJobLog ProcessingLog { get; }

        public CancellationToken StoppingToken { get; }

        public long StartedAt { get; }

        // Set by Register under the monitor's gate, before the entry is watched.
        public long Registration { get; set; }

        public CancellationMode RequestedCancellation => (CancellationMode)Volatile.Read(ref _requestedCancellation);

        public bool TakenOver => Volatile.Read(ref _takenOver);

        public DateTime? LastKeepAlive => Interlocked.Read(ref _lastKeepAlive) is var ticks and > 0
            ? new DateTime(ticks, DateTimeKind.Utc)
            : null;

        // Written by the monitor's loop, one renewal after another, and read by the worker when it lets go: the latest
        // renewal the database accepted, which is what the row holds, also when a correction of the database clock made it
        // earlier than the one before. Never the largest: that one could outlast the row's lease.
        public void KeepAliveRenewed(DateTime renewedAt) => Interlocked.Exchange(ref _lastKeepAlive, renewedAt.Ticks);

        public bool IsReleased
        {
            get
            {
                lock (_gate)
                {
                    return _released;
                }
            }
        }

        // This job's rows for one tick: its "Processing" row once it has run a whole tick (rule 6.12), and
        // its drained logs and progress. Null once its worker has let go.
        public List<JobLog>? TryTake(bool includeProcessing)
        {
            lock (_gate)
            {
                if (_released)
                {
                    return null;
                }

                var rows = Logs.Drain();
                rows.AddRange(Progress.Drain());
                if (includeProcessing && ProcessingLog.TakeFor(JobId) is { } processing)
                {
                    rows.Add(processing);
                }

                return rows;
            }
        }

        // Cancels the handler unless the job has already left: its worker disposes the token source
        // soon after, so cancelling a job that has gone could touch a disposed one. The mode is recorded
        // before the token is cancelled: the worker reads it only once it has seen the token cancelled. So is a
        // takeover.
        public async Task CancelAsync(CancellationMode mode, bool takenOver)
        {
            lock (_gate)
            {
                if (_released)
                {
                    return;
                }

                _released = true;
                Volatile.Write(ref _requestedCancellation, (int)mode);
                Volatile.Write(ref _takenOver, takenOver);
            }

            _owner.Remove(this);
            try
            {
                await _jobCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // The job finished and its worker let go of the token source in the meantime.
            }
        }

        // The worker disposes its registration more than once (explicitly, then its using), so the handler is
        // counted out once.
        public void Dispose()
        {
            lock (_gate)
            {
                _released = true;
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
            }

            Interlocked.Decrement(ref _owner._running);
            _owner.Remove(this);
        }
    }
}
