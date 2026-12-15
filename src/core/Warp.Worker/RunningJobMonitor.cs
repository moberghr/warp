using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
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
/// A row a tick has taken is the monitor's to write: the job's own completion no longer carries it. So a
/// save that fails after its job finished is tried again by later ticks, and the host waits for the tick
/// in flight when it stops (<see cref="StopAsync"/>).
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
    private readonly Dictionary<Guid, Entry> _entries = [];

    // Rows whose save failed after their job had finished. Only the loop touches them.
    private readonly List<UnwrittenLogs> _unwritten = [];
    private readonly TaskCompletionSource _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _loop;
    private TimeSpan _sinceRenewal;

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
        _tick = configuration.LogFlushInterval < _renewEvery ? configuration.LogFlushInterval : _renewEvery;
    }

    /// <summary>
    /// Renews the keep-alive of the given runs' jobs, stamping each with its worker, and returns the ones
    /// whose cancellation was requested; a row no longer the run's is left alone (<see cref="JobRunOwner"/>).
    /// Supplied by the provider (<c>IWarpSqlQueries.RenewRunningJobsAsync</c>).
    /// </summary>
    public delegate Task<IReadOnlyCollection<Guid>> RenewRunningJobs(
        DbContext context,
        IReadOnlyList<JobRunOwner> runs,
        DateTime now,
        CancellationToken ct);

    /// <summary>
    /// Starts watching a job. Dispose the result when the job's handler has returned, before its
    /// finalizing write: from then on the job is neither renewed nor flushed by this monitor.
    /// </summary>
    public IDisposable Register(
        JobRunOwner run,
        JobLogCollector logs,
        JobProgressCollector progress,
        DeferredJobLog processingLog,
        CancellationTokenSource jobCts,
        CancellationToken stoppingToken)
    {
        var entry = new Entry(this, run, logs, progress, processingLog, jobCts, _timeProvider.GetTimestamp(), stoppingToken);
        lock (_gate)
        {
            _entries[run.JobId] = entry;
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
            if (_entries.TryGetValue(entry.JobId, out var current) && ReferenceEquals(current, entry))
            {
                _entries.Remove(entry.JobId);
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
        // Taken per entry under its own lock, so a job whose worker has let go (Dispose) gives up nothing,
        // and a row a failed save took can go back to it.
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
                taken.Add(rows);
                rows.AddTo(logs);
            }
        }

        if (watched.Count == 0 || (!renew && logs.Count == 0))
        {
            return;
        }

        IReadOnlyCollection<Guid> cancelled = [];
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
            if (renew)
            {
                cancelled = await RenewAsync(context, watched).ConfigureAwait(false);
            }

            if (logs.Count > 0)
            {
                context.Set<JobLog>().AddRange(logs);
                await context.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);

                // Written: a failure from here on (the scope's disposal) must not put them back.
                taken.Clear();
            }
        }
        catch (Exception e) when (taken.Count > 0)
        {
            // Everything after the rows were taken is inside the try, creating the scope included. Back to
            // their jobs, for the next tick or the job's own finalizing write. A job that finished meanwhile
            // has made that write, so its rows stay here for the next tick.
            var finished = taken.Where(x => !x.PutBack()).ToList();
            _logger.LogWarning(e, "Failed to write the logs of {count} running jobs; the next tick retries ({finished} have finished meanwhile)", taken.Count, finished.Count);
            if (finished.Count > 0)
            {
                var rows = new List<JobLog>();
                finished.ForEach(x => x.AddTo(rows));
                _unwritten.Add(new UnwrittenLogs(rows));
            }
        }

        // Whether or not the logs were saved. Not awaited: CancelAsync returns only once the job token's
        // callbacks have run, and a handler's callback that blocks would hold the whole group's tick.
        foreach (var entry in watched.Where(x => cancelled.Contains(x.JobId)))
        {
            _logger.LogInformation("Job {jobId} cancellation requested, cancelling handler", entry.JobId);
            _ = CancelAsync(entry);
        }
    }

    private async Task<IReadOnlyCollection<Guid>> RenewAsync(DbContext context, List<Entry> watched)
    {
        // In id order, as the completion writes them, so the two never lock rows the opposite way round.
        var ordered = watched.OrderBy(x => x.JobId).ToArray();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        try
        {
            return await _renew(context, [.. ordered.Select(x => x.Run)], now, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The next check renews again; a missed renewal costs nothing until InvisibilityTimeout.
            _logger.LogWarning(e, "Failed to renew the keep-alive of {count} running jobs", ordered.Length);

            return [];
        }
    }

    // Each failed save on its own, never mixed with a running job's rows, so one the database keeps refusing
    // fails alone. Stops at the first failure: the database is most likely down, and the group's next
    // renewal must not wait for every one of them to time out.
    private async Task RetryUnwrittenAsync(bool last)
    {
        while (_unwritten.Count > 0)
        {
            var logs = _unwritten[0];
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
                context.Set<JobLog>().AddRange(logs.Rows);
                await context.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                _unwritten.RemoveAt(0);
            }
            catch (Exception e)
            {
                logs.Retries++;
                if (last)
                {
                    _logger.LogWarning(e, "Could not write {count} log rows of finished jobs before shutdown; they are lost", _unwritten.Sum(x => x.Rows.Count));
                }
                else if (logs.Retries >= MaxRetries)
                {
                    _unwritten.RemoveAt(0);
                    _logger.LogWarning(e, "Could not write {count} log rows of finished jobs after {retries} retries; they are lost", logs.Rows.Count, logs.Retries);
                }

                return;
            }
        }
    }

    private async Task CancelAsync(Entry entry)
    {
        try
        {
            await entry.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Cancelling job {jobId} failed", entry.JobId);
        }
    }

    private sealed class UnwrittenLogs
    {
        public UnwrittenLogs(List<JobLog> rows) => Rows = rows;

        public List<JobLog> Rows { get; }

        public int Retries { get; set; }
    }

    // What one tick took from one running job, so a failed save can return it.
    private sealed class Taken
    {
        private readonly Entry _entry;
        private readonly JobLog? _processing;
        private readonly List<JobLog> _logs;
        private readonly List<JobLog> _progress;

        public Taken(Entry entry, JobLog? processing, List<JobLog> logs, List<JobLog> progress)
        {
            _entry = entry;
            _processing = processing;
            _logs = logs;
            _progress = progress;
        }

        public int Count => (_processing == null ? 0 : 1) + _logs.Count + _progress.Count;

        public void AddTo(List<JobLog> rows)
        {
            if (_processing != null)
            {
                rows.Add(_processing);
            }

            rows.AddRange(_logs);
            rows.AddRange(_progress);
        }

        public bool PutBack() => _entry.PutBack(_processing, _logs, _progress);
    }

    private sealed class Entry : IDisposable
    {
        private readonly RunningJobMonitor _owner;
        private readonly CancellationTokenSource _jobCts;
        private readonly Lock _gate = new();
        private bool _released;

        public Entry(
            RunningJobMonitor owner,
            JobRunOwner run,
            JobLogCollector logs,
            JobProgressCollector progress,
            DeferredJobLog processingLog,
            CancellationTokenSource jobCts,
            long startedAt,
            CancellationToken stoppingToken)
        {
            _owner = owner;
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

        public JobLogCollector Logs { get; }

        public JobProgressCollector Progress { get; }

        public DeferredJobLog ProcessingLog { get; }

        public CancellationToken StoppingToken { get; }

        public long StartedAt { get; }

        // This job's rows for one tick: its "Processing" row once it has run a whole tick (rule 6.12), and
        // its drained logs and progress. Null once its worker has let go.
        public Taken? TryTake(bool includeProcessing)
        {
            lock (_gate)
            {
                if (_released)
                {
                    return null;
                }

                var processing = includeProcessing ? ProcessingLog.TakeFor(JobId) : null;

                return new Taken(this, processing, Logs.Drain(), Progress.Drain());
            }
        }

        // False when the job has finished since: its own write has gone, so the monitor keeps these.
        public bool PutBack(JobLog? processing, List<JobLog> logs, List<JobLog> progress)
        {
            lock (_gate)
            {
                if (_released)
                {
                    return false;
                }

                if (processing != null)
                {
                    ProcessingLog.Restore(processing);
                }

                Logs.Requeue(logs);
                Progress.Forget(progress);

                return true;
            }
        }

        // Cancels the handler unless the job has already left: its worker disposes the token source
        // soon after, so cancelling a job that has gone could touch a disposed one.
        public async Task CancelAsync()
        {
            lock (_gate)
            {
                if (_released)
                {
                    return;
                }

                _released = true;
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

        public void Dispose()
        {
            lock (_gate)
            {
                _released = true;
            }

            _owner.Remove(this);
        }
    }
}
