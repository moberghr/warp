using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Worker.Services;

namespace Warp.Worker;

/// <summary>
/// A single job completion waiting to be persisted: the mutated <see cref="Job"/> entity, the run that
/// finished it (the write is skipped once the row is no longer that run's, <see cref="JobRunOwner"/>),
/// the counters to insert, and the log entries to insert (final state log + any drained handler logs). The
/// per-type / per-handler statistics travel as one <see cref="JobStatSample"/>, expanded into keys at the flush.
/// <c>IfCancelled</c> is set on a failed or requeued completion: how it ends if its job was cancelled or deleted meanwhile.
/// <c>HandedBack</c> marks a job whose handler never started, put back on its queue (<see cref="NeverStartedHandBack"/>):
/// once written it is announced as an enqueue. <c>RetryUntil</c> is how long a transient failure of its write may be
/// retried past the first three: until its job's lease would be taken back (<see cref="FinalizingWriteRetry.RetryUntil"/>).
/// </summary>
internal readonly record struct PendingCompletion(
    Job Job,
    JobRunOwner Owner,
    IReadOnlyList<Counter> Counters,
    IReadOnlyList<JobLog> Logs,
    ErrorOccurrence? Occurrence = null,
    JobStatSample? Stats = null,
    PendingCancellation? IfCancelled = null,
    bool HandedBack = false,
    DateTime RetryUntil = default);

/// <summary>
/// What a flush took, for the wake that follows it (rule 6.11): the distinct parents of the flushed
/// jobs, the flushed jobs that reached a terminal state, and the queues of the jobs it handed back
/// (rule 6.3; empty unless the host is stopping).
/// </summary>
internal readonly record struct FlushedJobs(IReadOnlyCollection<Guid> Parents, IReadOnlyCollection<Guid> Settled, IReadOnlyCollection<string>? HandedBackQueues = null);

/// <summary>
/// The buffer of pending completions of one dispatcher worker GROUP (rule 6.13). Flushes all buffered
/// entries in one set-based statement (inside a transaction only when an error occurrence is saved with
/// them) when the size or time threshold is reached, when the group is idle (nothing outstanding and its
/// last claim came back short), or on shutdown. One per group, not per worker: a worker's own buffer was
/// flushed every time that worker found the channel empty for a moment, which at ten workers was a
/// transaction for every two jobs.
/// <para>
/// On <see cref="DbUpdateException"/> (concurrency mismatch, phantom row, etc.) the flush
/// recursively splits the batch in half to isolate the failing entries. A single-entry partition
/// that still fails for a reason that will repeat is written as <c>Failed</c> instead (rule 6.13), so
/// that recovery does not run it again without end; it is dropped, its row left <c>Processing</c> for
/// <c>StaleJobRecovery</c>, only when that write fails too, when the failure was transient, or for a job
/// handed back while the host stops. Non-<see cref="DbUpdateException"/> failures propagate to the caller.
/// </para>
/// </summary>
internal sealed class CompletionBatch
{
    /// <summary>
    /// Writes finished jobs, each guarded by the run at the same index, and returns the ids it wrote.
    /// Supplied by the provider (<c>IWarpSqlQueries.CompleteJobsAsync</c>).
    /// </summary>
    public delegate Task<IReadOnlyCollection<Guid>> CompleteJobs(
        DbContext context,
        IReadOnlyList<Job> jobs,
        IReadOnlyList<JobRunOwner> owners,
        IReadOnlyList<JobLog> logs,
        CancellationToken cancellationToken);

    // Job id order: the order a statement writes its rows in, and how a repeated job is found (HasRepeatedJob).
    private static readonly Comparer<PendingCompletion> ById = Comparer<PendingCompletion>.Create(static (x, y) => x.Job.Id.CompareTo(y.Job.Id));

    // Guards the buffer and its timestamp. One worker owns a batch and is the only caller in normal
    // running, so this is never contended there. The second caller is WarpDispatcherWorker.StopAsync,
    // which flushes from the host's shutdown thread and, when the shutdown timeout expires with a
    // handler still running, can do so while the worker loop is adding to the same buffer. Unguarded,
    // a completion added between the copy and the clear was dropped (the job then waited for
    // StaleJobRecovery and ran twice), and List<T> is not safe for that use at all. Held only for the
    // in-memory swap, never across the database write.
    private readonly Lock _gate = new();
    private readonly List<PendingCompletion> _buffer;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly IDatabaseExceptionClassifier _exceptionClassifier;
    private readonly WarpCounterBuffer _counterBuffer;
    private readonly CompleteJobs _completeJobs;
    private readonly int _batchSize;
    private readonly TimeSpan _flushInterval;

    // When the host began to stop (CompletionFlusher.StopAsync), on the monotonic clock. Past the first three retries, a
    // write is retried no longer than FinalizingWriteRetry.StopBudget after it.
    private readonly FinalizingWriteRetry.StopTime _stopTime;
    private DateTimeOffset? _firstEntryTimestamp;

    // Set only on a batch from OpenForLateCompletions: the context it writes through, instead of one per statement.
    private DbContext? _heldContext;

    // Numbers each buffer: a drain ends the current one. A flush timer is started for one buffer and
    // must not flush a later one, which may be only a moment old.
    private long _generation;

    public CompletionBatch(
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger logger,
        IDatabaseExceptionClassifier exceptionClassifier,
        int batchSize,
        TimeSpan flushInterval,
        WarpCounterBuffer counterBuffer,
        CompleteJobs completeJobs,
        int? backpressureThreshold = null)
    {
        _counterBuffer = counterBuffer;
        _completeJobs = completeJobs;
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _stopTime = new FinalizingWriteRetry.StopTime(timeProvider);
        _logger = logger;
        _exceptionClassifier = exceptionClassifier;
        _batchSize = batchSize <= 0 ? 1 : batchSize;
        _flushInterval = flushInterval;
        _buffer = new List<PendingCompletion>(_batchSize);
        BackpressureThreshold = backpressureThreshold ?? Math.Max(MaxBuffersPerStatement * _batchSize, MinBackpressureThreshold);
    }

    /// <summary>
    /// A second batch that writes through one context opened now, for completions that arrive once the host's
    /// service provider is disposed and nothing can be resolved any more (#446). One flush at a time: they
    /// share the context. Disposing <paramref name="scope"/> gives the context back.
    /// </summary>
    internal CompletionBatch OpenForLateCompletions(out IDisposable scope)
    {
        scope = LateWriteContext.Open(_scopeFactory, out var context);

        return new CompletionBatch(_scopeFactory, _timeProvider, _logger, _exceptionClassifier, _batchSize, _flushInterval, _counterBuffer, _completeJobs, BackpressureThreshold)
        {
            _heldContext = context,
        };
    }

    // Marks the host as stopping: the write in flight, and every later one, then retries no longer than
    // FinalizingWriteRetry.StopBudget past its first three retries.
    internal void Stopping() => _stopTime.Mark();

    // A statement writes at most this many buffers' worth of jobs, and past the same number of buffers
    // unwritten a worker waits for the write in flight before taking its next job (#348).
    internal const int MaxBuffersPerStatement = 4;

    public int Count => _buffer.Count;

    // Never below four default buffers' worth: with a small CompletionBatchSize (1 writes each completion
    // as it comes) a threshold of 4 x the size was reached all the time under ordinary load, and the waiting
    // workers made the flushes smaller (CI, batch size 1, 10 workers: +12.8% statements per job, -25%
    // jobs/s). The bound is for a slow database, not for a small batch size.
    internal const int MinBackpressureThreshold = 200;

    // How many unwritten completions a group may hold before its workers wait for the write in flight.
    public int BackpressureThreshold { get; }

    public bool IsFull => _buffer.Count >= _batchSize;

    public bool IsTimeElapsed =>
        _firstEntryTimestamp is { } first
        && _timeProvider.GetUtcNow() - first >= _flushInterval;

    /// <summary>
    /// Buffers a completion. Returns <c>true</c> when it is the first of a new buffer, which is when the
    /// caller starts the clock on <see cref="FlushInterval"/>.
    /// </summary>
    public bool Add(PendingCompletion entry) => Add(entry, out _);

    /// <summary>
    /// Buffers a completion. Returns <c>true</c> when it is the first of a new buffer, with that buffer's
    /// <paramref name="generation"/>: a flush timer started for it asks <see cref="Holds"/> before flushing.
    /// </summary>
    public bool Add(PendingCompletion entry, out long generation)
    {
        lock (_gate)
        {
            var first = _buffer.Count == 0;
            if (first)
            {
                _firstEntryTimestamp = _timeProvider.GetUtcNow();
            }

            _buffer.Add(entry);
            generation = _generation;

            return first;
        }
    }

    /// <summary>
    /// Whether the buffer numbered <paramref name="generation"/> is still waiting to be flushed: it was
    /// not drained since, by a full buffer, an idle group or another timer.
    /// </summary>
    public bool Holds(long generation)
    {
        lock (_gate)
        {
            return _generation == generation && _buffer.Count > 0;
        }
    }

    public TimeSpan FlushInterval => _flushInterval;

    // The number of the buffer currently filling, or null while it holds nothing. Read with the count under one
    // lock: a buffer number is only handed out once a completion is in it, since the number stays the same until
    // a drain, and marking an empty buffer due would mark the first buffer of the next burst due before it filled.
    internal long? HeldGeneration
    {
        get
        {
            lock (_gate)
            {
                return _buffer.Count > 0 ? _generation : null;
            }
        }
    }

    // Takes everything buffered so far and leaves the buffer empty, as one step.
    internal PendingCompletion[] Drain()
    {
        lock (_gate)
        {
            if (_buffer.Count == 0)
            {
                return [];
            }

            var pending = _buffer.ToArray();
            _buffer.Clear();
            _firstEntryTimestamp = null;
            _generation++;

            return pending;
        }
    }

    /// <summary>
    /// Persists the buffered completions and returns what it took. On success (including poison-drops isolated via split)
    /// the buffer is cleared. On transient failure (non-<see cref="DbUpdateException"/>) the buffer
    /// is already drained — the exception propagates and the orphaned <c>Processing</c> rows are
    /// recovered by <c>StaleJobRecovery</c>.
    /// <para>
    /// No cancellation parameter on purpose: once the buffer is drained, cancelling an in-flight
    /// flush would orphan the drained entries (the split-on-failure recursion makes re-queuing
    /// them unsound). DB operations run under <see cref="CancellationToken.None"/> so graceful
    /// shutdown still commits any in-flight batch.
    /// </para>
    /// </summary>
    public Task<FlushedJobs> FlushAsync() => FlushAsync(CancellationToken.None);

    // Written in statements of at most four buffers' worth: completions keep arriving while a flush is in
    // flight, so a buffer can hold more than its size, and one statement for all of them was unbounded.
    public async Task<FlushedJobs> FlushAsync(CancellationToken cancellationToken)
    {
        var pending = Drain();
        if (pending.Length == 0)
        {
            return new FlushedJobs([], []);
        }

        // Only while the host stops does a worker hand a job back, so nothing is allocated for this otherwise.
        var handedBack = Array.Exists(pending, x => x.HandedBack) ? new HashSet<string>(StringComparer.Ordinal) : null;
        var perStatement = MaxBuffersPerStatement * _batchSize;
        for (var start = 0; start < pending.Length; start += perStatement)
        {
            await FlushRangeAsync(pending, start, Math.Min(perStatement, pending.Length - start), handedBack, cancellationToken);
        }

        return new FlushedJobs((IReadOnlyCollection<Guid>?)ParentsOf(pending) ?? [], SettledOf(pending), handedBack);
    }

    // The flushed jobs that reached a terminal state (not the requeued ones): a continuation may wait
    // on each.
    private static List<Guid> SettledOf(PendingCompletion[] pending)
    {
        var settled = new List<Guid>(pending.Length);
        settled.AddRange(pending
            .Where(x => x.Job.CurrentState is State.Completed or State.Failed or State.Deleted)
            .Select(x => x.Job.Id));

        return settled;
    }

    // The distinct parents of the flushed jobs, for the wake that follows (rule 6.11). Most jobs have
    // none, so nothing is allocated for them.
    private static HashSet<Guid>? ParentsOf(PendingCompletion[] pending)
    {
        HashSet<Guid>? parents = null;
        foreach (var entry in pending)
        {
            if (entry.Job.ParentJobId is { } parent)
            {
                parents ??= [];
                parents.Add(parent);
            }
        }

        return parents;
    }

    // lastResort: the range is the Failed ending of a completion that could not be written (AsUnwritable); should it
    // fail too, it is dropped.
    private async Task FlushRangeAsync(PendingCompletion[] entries, int start, int count, HashSet<string>? handedBack, CancellationToken cancellationToken, bool lastResort = false)
    {
        if (count == 0)
        {
            return;
        }

        // One statement carries each job once. Two completions of one job in a flush are two runs of it (the job
        // was taken back and claimed again by this group): the statement accepts only the run that holds the row,
        // but it returns job ids and inserts log rows by job id, so both runs' log rows were written and both
        // counted. The repeats go in a statement of their own, after this one, where a run that no longer holds
        // the row writes nothing and counts nothing.
        if (HasRepeatedJob(entries, start, count))
        {
            var (once, repeats) = SplitRepeatedJobs(entries, start, count);
            await FlushRangeAsync(once, 0, once.Length, handedBack, cancellationToken);
            await FlushRangeAsync(repeats, 0, repeats.Length, handedBack, cancellationToken);

            return;
        }

        // Retry-on-deadlock outer loop: SQL Server 1205 / PG 40P01 are transient (the deadlock
        // monitor picked us as victim; the surviving transaction commits). Retry the whole batch
        // before falling through to the split-on-failure path so we don't fragment the batch
        // unnecessarily on a contention spike.
        var attempt = 0;
        var retryUntil = RetryUntilOf(entries, start, count);
        List<PendingCompletion>? refused = null;
        while (true)
        {
            IReadOnlyCollection<Guid>? statementWrote = null;
            try
            {
                // A held context still tracks what its last statement saved.
                _heldContext?.ChangeTracker.Clear();
                using var scope = _heldContext is null ? _scopeFactory.CreateScope() : null;
                var context = _heldContext ?? scope!.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

                // The jobs and their log rows go in one set-based statement (rule 6.13), not through the
                // change tracker, which writes one UPDATE and one INSERT per row. Only an error-grouping
                // inbox row (§8.29), which a failed attempt carries, is still saved by EF, in the same
                // transaction.
                var finished = new PendingCompletion[count];
                var logs = new List<JobLog>(count * 2);
                var occurrences = false;
                for (var i = 0; i < count; i++)
                {
                    var entry = entries[start + i];
                    finished[i] = entry;
                    logs.AddRange(entry.Logs);

                    if (entry.Occurrence is { } occurrence)
                    {
                        context.Set<ErrorOccurrence>().Add(occurrence);
                        occurrences = true;
                    }
                }

                // A transaction only when an error occurrence has to commit with the batch. The completion
                // is atomic by itself (IWarpSqlQueries.CompleteJobsAsync), so a batch with nothing else to
                // save sends no BEGIN and no COMMIT: two statements per flush on PostgreSQL, which on a
                // lightly loaded worker (a job or two per flush) was most of its per-job statement count.
                // No savepoint around the save (rule 6.12): a failure abandons this transaction and the
                // split below starts new ones.
                context.Database.AutoSavepointsEnabled = false;
                await using var transaction = occurrences
                    ? await context.Database.BeginTransactionAsync(cancellationToken)
                    : null;

                // In id order (sorted by HasRepeatedJob), so two statements that ever touch the same rows lock them
                // the same way round.
                var written = await _completeJobs(context, [.. finished.Select(x => x.Job)], [.. finished.Select(x => x.Owner)], logs, cancellationToken);
                statementWrote = written;
                if (transaction is not null)
                {
                    await context.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }

                // Only once the batch has COMMITTED do its increments become real, so a rolled-back or
                // retried batch cannot leave them counted. A job the statement skipped, because its row
                // was deleted while it ran or is no longer this run's, counts nothing either.
                var writtenIds = written.Count == count ? null : written.ToHashSet();

                // Summed here first, then added to the process-wide buffer once per key: every job of a flush
                // increments the same ~20 keys, and adding each job's increments one by one contended on the
                // buffer's per-key locks with every other worker of the process.
                var totals = new Dictionary<string, long>(StringComparer.Ordinal);
                JobStatTally? stats = null;
                for (var i = start; i < start + count; i++)
                {
                    if (writtenIds != null && !writtenIds.Contains(entries[i].Job.Id))
                    {
                        // Refused because its job was cancelled or deleted while it ran, or because the row is
                        // not this run's: the read below tells which (#490).
                        if (entries[i].IfCancelled != null)
                        {
                            (refused ??= []).Add(entries[i]);

                            continue;
                        }

                        _logger.LogInformation(
                            "Discarding the completion of job {jobId}: its row no longer exists, or was taken back and claimed again while this run held it",
                            entries[i].Job.Id);

                        continue;
                    }

                    // Written as handed back (a request meanwhile was refused above): announced once committed.
                    if (entries[i].HandedBack)
                    {
                        handedBack?.Add(NeverStartedHandBack.Announcement(entries[i].Job).Queue!);
                    }

                    foreach (var counter in entries[i].Counters)
                    {
                        totals[counter.Key] = totals.GetValueOrDefault(counter.Key) + counter.Value;
                    }

                    if (entries[i].Stats is { } sample)
                    {
                        (stats ??= new JobStatTally()).Add(sample);
                    }
                }

                // The jobs' type/handler statistics, summed per distinct sample and spelled out as keys once.
                stats?.ExpandInto((key, value) => totals[key] = totals.GetValueOrDefault(key) + value);

                foreach (var (key, value) in totals)
                {
                    _counterBuffer.Add(key, value);
                }

                break;
            }
            catch (Exception ex) when (FinalizingWriteRetry.IsTransient(_exceptionClassifier, ex) && ShouldRetry(attempt, retryUntil))
            {
                // A command timeout or a dropped connection is transient too. The single worker retries its
                // finalizing write by the same rule (rule 8.33 lockstep): while the jobs' leases hold, so an outage
                // of a few seconds does not leave finished jobs to be recovered and run again.
                // The text up to "failure" is matched by the fault suite (CutCompletionScenario).
                _logger.LogWarning(
                    ex,
                    "Completion flush hit a transient failure ({count} jobs, attempt {attempt}); retrying after backoff",
                    count,
                    attempt + 1);

                // On the database clock, as the leases it is bounded by.
                await Task.Delay(FinalizingWriteRetry.Backoff(attempt), _timeProvider, cancellationToken);
                attempt++;
            }
            catch (Exception ex) when (FinalizingWriteRetry.IsTransient(_exceptionClassifier, ex))
            {
                // Past the bound, whatever the exception's type (a bare timeout or socket error included) and however
                // many jobs: the database stayed unreachable for as long as the jobs' leases allowed, and smaller
                // statements would fail the same way while the leases run out. Only this range is left Processing for
                // StaleJobRecovery, which a write arriving later could not change anyway (the run id); the flush's
                // other ranges are still written. The text is matched by the fault suite (CutCompletionScenario).
                _logger.LogError(
                    ex,
                    "Could not write the completions of {count} jobs after {retries} retries; they stay Processing and StaleJobRecovery takes them over",
                    count,
                    attempt);

                return;
            }
            catch (DbUpdateException ex) when (attempt > 0 && statementWrote is { Count: 0 } && _exceptionClassifier.IsUniqueConstraintViolation(ex))
            {
                // The earlier attempt's COMMIT reached the database and its reply was lost: the retry's statement found
                // none of the range's rows still the run's, and the error occurrences it saves again are refused by
                // their key. The statement and the occurrences commit in one transaction, so the earlier attempt wrote
                // them all: this retry is refused by the run id (rule 6.13) and discarded, as the single worker
                // discards its own (rule 8.33 lockstep). Not split, never written Failed; nothing is counted.
                _logger.LogDebug(ex, "The retried completion flush of {count} jobs was refused: its earlier attempt had committed", count);
                for (var i = start; i < start + count; i++)
                {
                    _logger.LogInformation(
                        "Discarding the completion of job {jobId}: its row no longer exists, or was taken back and claimed again while this run held it",
                        entries[i].Job.Id);
                }

                return;
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                if (count == 1)
                {
                    // A write that fails for a reason that will repeat is not left to StaleJobRecovery, which would
                    // run the job again and fail its write again without end: the job is written Failed, as the
                    // single worker's failure arm ends it. A job handed back while the host stops, and a Failed
                    // ending that cannot be written either, are left Processing for recovery.
                    var entry = entries[start];
                    if (!lastResort && !entry.HandedBack)
                    {
                        _logger.LogError(
                            ex,
                            "The completion of job {jobId} could not be written; the job is written as Failed so that it is not run again",
                            entry.Job.Id);
                        await FlushRangeAsync([AsUnwritable(entry, ex)], 0, 1, handedBack, cancellationToken, lastResort: true);

                        return;
                    }

                    _logger.LogError(
                        ex,
                        "Dropping poison completion for job {jobId}; StaleJobRecovery will recover the underlying Processing row",
                        entry.Job.Id);
                    return;
                }

                var mid = count / 2;
                await FlushRangeAsync(entries, start, mid, handedBack, cancellationToken, lastResort);
                await FlushRangeAsync(entries, start + mid, count - mid, handedBack, cancellationToken, lastResort);

                return;
            }
        }

        // Statements of their own, after the batch has committed and counted, so a failure here never repeats
        // the batch. Sent only when a failed or requeued job was refused. A resend is refused again only when the
        // request changed once more (a delete over a cancel); the modes only ever move towards a delete, and a
        // deleted job is never refused for its mode, so this ends.
        if (refused != null && await AsCancelledAsync(refused, cancellationToken) is { Length: > 0 } resend)
        {
            await FlushRangeAsync(resend, 0, resend.Length, handedBack, cancellationToken);
        }
    }

    // The latest bound among the range's completions: the statement writes them all or none, and the job whose lease
    // lasts longest is still worth the retry.
    private static DateTime RetryUntilOf(PendingCompletion[] entries, int start, int count)
    {
        var until = DateTime.MinValue;
        for (var i = start; i < start + count; i++)
        {
            if (entries[i].RetryUntil > until)
            {
                until = entries[i].RetryUntil;
            }
        }

        return until;
    }

    // A late batch (OpenForLateCompletions) writes after its host has stopped: three retries, as before.
    private bool ShouldRetry(int retries, DateTime retryUntil)
    {
        return FinalizingWriteRetry.ShouldRetry(
            retries,
            _timeProvider.GetUtcNow().UtcDateTime,
            _heldContext is null ? retryUntil : DateTime.MinValue,
            _stopTime.Elapsed);
    }

    // The Failed ending of a completion whose write fails for a reason that will repeat (rule 6.13): Failed, no
    // expiry (rule 8.2), guarded by the same run, one Failed log row that names the write failure's exception type
    // only (never its message, which can quote the values written), stats:failed once and the job's statistics as a
    // failure. The attempt's other rows (its log lines, progress, the deferred "Processing" row, its error
    // occurrence) are left out: any of them may be what the database refuses. A deadline counter stays, since the
    // job ends either way. No request is read again: a cancel or delete pending on the row refuses this write, and
    // recovery settles the request.
    private PendingCompletion AsUnwritable(PendingCompletion entry, Exception failure)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var hourSuffix = OutcomeStatKeys.HourSuffix(now);
        var job = entry.Job;
        job.CurrentState = State.Failed;
        job.ExpireAt = null;

        var counters = new List<Counter>
        {
            new() { Key = OutcomeStatKeys.Failed, Value = 1 },
            new() { Key = OutcomeStatKeys.Hourly(OutcomeStatKeys.Failed, hourSuffix), Value = 1 },
        };
        counters.AddRange(entry.Counters.Where(x => !x.Key.StartsWith("stats:", StringComparison.Ordinal)));

        var log = new JobLog
        {
            JobId = job.Id,
            EventType = JobLogEventTypes.Failed,
            Timestamp = now,
            Level = "Error",
            Message = $"The job's completion could not be written ({failure.GetType().Name}); it is failed so that it is not run again",
            WorkerId = entry.Owner.WorkerId,
        };

        return new PendingCompletion(
            job,
            entry.Owner,
            counters,
            [log],
            Stats: entry.Stats is { } sample ? sample with { OutcomeToken = JobStatsKeys.FailedToken } : null,
            RetryUntil: entry.RetryUntil);
    }

    // Whether a job appears twice in the range. Sorts the range in place by job id, the order the statement takes
    // anyway, and compares neighbours: no set and no copy for a flush that holds each job once.
    private static bool HasRepeatedJob(PendingCompletion[] entries, int start, int count)
    {
        if (count < 2)
        {
            return false;
        }

        Array.Sort(entries, start, count, ById);
        for (var i = start + 1; i < start + count; i++)
        {
            if (entries[i].Job.Id == entries[i - 1].Job.Id)
            {
                return true;
            }
        }

        return false;
    }

    // The range's first completion of each job, and the others.
    private static (PendingCompletion[] Once, PendingCompletion[] Repeats) SplitRepeatedJobs(PendingCompletion[] entries, int start, int count)
    {
        var seen = new HashSet<Guid>();
        var once = new List<PendingCompletion>(count);
        var repeats = new List<PendingCompletion>();
        for (var i = start; i < start + count; i++)
        {
            (seen.Add(entries[i].Job.Id) ? once : repeats).Add(entries[i]);
        }

        return ([.. once], [.. repeats]);
    }

    // The refused completions, written again as their requests ask (PendingCancellation). The mode is read from
    // the rows, once for all of them, only because a completion was refused: the statement does not say why, and
    // a cancel and a delete end a job differently. A row no longer this run's, or carrying no request, is not
    // written again. When the read fails the jobs stay Processing, and StaleJobRecovery ends them as their
    // requests ask.
    private async Task<PendingCompletion[]> AsCancelledAsync(List<PendingCompletion> refused, CancellationToken cancellationToken)
    {
        Dictionary<Guid, (CancellationMode Mode, Guid? RunId)> stored;
        try
        {
            // A late batch has only its held context: the provider is disposed, nothing can be resolved (#446).
            _heldContext?.ChangeTracker.Clear();
            using var scope = _heldContext is null ? _scopeFactory.CreateScope() : null;
            var context = _heldContext ?? scope!.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
            var ids = refused.ConvertAll(x => x.Job.Id);
            stored = await context.Set<Job>()
                .AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .Where(x => x.CurrentState == State.Processing)
                .Select(x => new { x.Id, x.CancellationMode, x.RunId })
                .ToDictionaryAsync(x => x.Id, x => (x.CancellationMode, x.RunId), cancellationToken);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not read why the completion of {count} jobs was refused; StaleJobRecovery will end them", refused.Count);

            return [];
        }

        var resend = new List<PendingCompletion>(refused.Count);
        foreach (var entry in refused)
        {
            if (!stored.TryGetValue(entry.Job.Id, out var row) || row.RunId != entry.Owner.RunId || row.Mode == CancellationMode.None)
            {
                _logger.LogInformation(
                    "Discarding the completion of job {jobId}: its row no longer exists, or was taken back and claimed again while this run held it",
                    entry.Job.Id);

                continue;
            }

            // Either way without the error occurrence: the refused write's transaction has already saved it.
            resend.Add(PendingCancellation.Overrides(entry.Job.CurrentState, row.Mode)
                ? AsCancelled(entry, entry.IfCancelled!, row.Mode)
                : entry with { IfCancelled = null, Occurrence = null });
        }

        return [.. resend];
    }

    // The dispatcher half of WarpWorkerService.FinalizeAsCancelled: the two move together. The error occurrence
    // is left out because the refused write's transaction has already saved it.
    private PendingCompletion AsCancelled(PendingCompletion entry, PendingCancellation ifCancelled, CancellationMode mode)
    {
        var cancelled = ifCancelled.Apply(entry.Job, mode, _timeProvider.GetUtcNow().UtcDateTime);

        // Still overridable: should the request change again before this is written (a delete over the cancel just
        // applied), the resend is refused in its turn and ends as that one asks, replacing this final row (rule 8.5).
        return new PendingCompletion(
            entry.Job,
            entry.Owner,
            [
                .. cancelled.CounterKeys.Select(x =>
                    new Counter
                    {
                        Key = x,
                        Value = 1,
                    }),
            ],
            [.. entry.Logs.Where(x => !ifCancelled.IsReplaced(x)), cancelled.Log],
            IfCancelled: ifCancelled.After(cancelled),
            RetryUntil: entry.RetryUntil);
    }
}
