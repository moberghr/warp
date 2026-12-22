using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Warp.Core.Events;
using Warp.Core.Notifications;
using Warp.Core.Services;

namespace Warp.Worker;

/// <summary>
/// Writes a dispatcher worker group's completions (rule 6.13). Workers only add to the group's
/// <see cref="CompletionBatch"/> and go back to their channel; this one loop does every write, so no
/// worker waits on the database for a job it has already finished, and the group never has two flushes
/// in flight. While a write runs, the next buffer fills behind it.
/// <para>
/// A buffer is flushed when it is full, when the group is idle (nothing left claimed and its last claim came
/// back short, <see cref="DispatcherWorkerAvailability.IsDrained"/>), or when its own timer (started by its
/// first completion) fires and it is still waiting. Whoever sees a trigger wakes the
/// loop, and the loop checks the triggers again before it writes, so a stale wake writes nothing.
/// </para>
/// </summary>
internal sealed class CompletionFlusher<TContext> : IDisposable
    where TContext : DbContext
{
    private readonly CompletionBatch _batch;
    private readonly DispatcherWorkerAvailability _availability;
    private readonly TimeProvider _timeProvider;
    private readonly ServerTaskSignals<TContext> _signals;
    private readonly IWarpNotificationTransport _notificationTransport;
    private readonly ILogger _logger;
    private readonly KeyValuePair<string, object?> _diagnosticsTag;

    // Coalescing wake: one pending wake is enough, the loop re-reads the triggers itself.
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });

    // The generation of the buffer whose timer has fired, or -1.
    private long _dueGeneration = -1;

    // When the current buffer's first completion arrived, for the opt-in flush-age timing; 0 if unknown.
    private long _bufferStartedAt;
    private Task? _loop;

    // Completed when a write ends, then replaced: a worker that found the group holding too many unwritten
    // completions waits on the one current when it added (#348).
    private TaskCompletionSource _writeEnded = NewWriteEnded();

    // Cancelled when StopAsync's token fires with a write still running.
    private readonly CancellationTokenSource _lifetime = new();

    // Read once: a handler that outlived the shutdown adds its completion after the host has disposed
    // this flusher, and reading the token of a disposed source throws before anything is written.
    private readonly CancellationToken _lifetimeToken;
    private readonly Lock _stopGate = new();
    private bool _stopped;

    // Opened by StopAsync when the workers stopped with a job still running: where that job's completion is
    // written (#446). One write at a time, since they share one context.
    private CompletionBatch? _lateBatch;
    private IDisposable? _lateScope;
    private readonly SemaphoreSlim _lateWrites = new(1, 1);

    public CompletionFlusher(
        CompletionBatch batch,
        DispatcherWorkerAvailability availability,
        TimeProvider timeProvider,
        ServerTaskSignals<TContext> signals,
        IWarpNotificationTransport notificationTransport,
        ILogger logger,
        KeyValuePair<string, object?> diagnosticsTag)
    {
        _lifetimeToken = _lifetime.Token;
        _batch = batch;
        _diagnosticsTag = diagnosticsTag;
        _availability = availability;
        _timeProvider = timeProvider;
        _signals = signals;
        _notificationTransport = notificationTransport;
        _logger = logger;

        // The dispatcher's claim came back short with nothing outstanding: the group is idle now.
        _availability.OnIdle(FlushIdleGroup);
    }

    public void Start()
    {
        _loop = Task.Run(RunAsync, CancellationToken.None);
    }

    // _lateWrites is not disposed (rule 2.22). Called once every worker loop has ended.
    public void Dispose()
    {
        // Ends a completion timer still pending (the final flush took its buffer), so it does not hold the flusher
        // until CompletionFlushInterval, or for good on a clock that does not move.
        _lifetime.Cancel();
        _lifetime.Dispose();
        _lateScope?.Dispose();
    }

    /// <summary>
    /// Buffers a finished job; the first completion of a buffer starts its timer. After
    /// <see cref="StopAsync"/> has made its final flush (a handler that outlived the shutdown), the
    /// completion is written at once instead, since nothing would write the buffer any more, and under no
    /// token: the flusher's own may have fired at shutdown.
    /// <para>
    /// Backpressure (#348): when the group already holds <see cref="CompletionBatch.BackpressureThreshold"/>
    /// unwritten completions, the worker waits for the write in flight to end before it takes its next
    /// job, still holding its slot, so the group claims nothing more meanwhile. A slow or hung database
    /// then stops the group instead of growing the number of finished jobs a crash would run again. Under
    /// normal load the buffer never gets there and this is one comparison. The wait ends early on
    /// <paramref name="cancellationToken"/>: the completion is buffered, and the final flush writes it.
    /// </para>
    /// </summary>
    public ValueTask AddAsync(PendingCompletion completion, CancellationToken cancellationToken = default)
    {
        lock (_stopGate)
        {
            if (!_stopped)
            {
                // Taken before adding: a write that ends in between completes it, and the worker goes on.
                var writeEnded = Volatile.Read(ref _writeEnded).Task;
                Buffer(completion);

                return _batch.Count < _batch.BackpressureThreshold
                    ? default
                    : WaitForWriteAsync(writeEnded, cancellationToken);
            }

            (_lateBatch ?? _batch).Add(completion, out _);
        }

        return new ValueTask(_lateBatch is { } late ? WriteLateAsync(late) : FlushSafelyAsync(_batch, CancellationToken.None));
    }

    private async Task WriteLateAsync(CompletionBatch late)
    {
        await _lateWrites.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            // The write before this one may have taken this completion too.
            if (late.Count > 0)
            {
                await FlushSafelyAsync(late, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _lateWrites.Release();
        }
    }

    private static TaskCompletionSource NewWriteEnded() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async ValueTask WaitForWriteAsync(Task writeEnded, CancellationToken cancellationToken)
    {
        try
        {
            await writeEnded.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping: the completion is buffered and the final flush writes it.
        }
    }

    // Releases the workers waiting on the write that just ended, and starts the next one's wait.
    private void EndWrite() => Interlocked.Exchange(ref _writeEnded, NewWriteEnded()).TrySetResult();

    private void Buffer(PendingCompletion completion)
    {
        if (_batch.Add(completion, out var generation))
        {
            if (DispatcherDiagnostics.FlushAge.Enabled)
            {
                Interlocked.Exchange(ref _bufferStartedAt, Stopwatch.GetTimestamp());
            }

            _ = WakeWhenDueAsync(generation);
        }

        if (_batch.IsFull)
        {
            Wake();
        }
    }

    /// <summary>
    /// Called by a worker after it hands its slot back, with the jobs still outstanding at that moment:
    /// when the group had nothing left claimed AND its last claim came back short, the group is idle and
    /// what is buffered is written, so the last job of a burst and a lone job never wait for the timer.
    /// A group whose last claim came back FULL is busy: with prefetch off it runs dry between every two
    /// claims, and writing there was one completion statement and one commit per claim (about 8.6 jobs
    /// each at 1x10, where Acta wrote ~128). Its completions wait for the size and interval triggers; if
    /// the next claim then comes back short, the dispatcher reports the group idle
    /// (<see cref="DispatcherWorkerAvailability.ClaimEnded"/>) and the buffer is written then. The buffer
    /// is marked due here, like a timer marks its own: by the time the loop runs, the dispatcher may have
    /// claimed the next job, and a live read of the outstanding count would then leave this completion
    /// waiting for the timer.
    /// </summary>
    public void SlotReleased(int remaining)
    {
        if (remaining == 0 && _availability.IsDrained)
        {
            FlushIdleGroup();
        }
    }

    /// <summary>
    /// Ends the loop and writes whatever is still buffered, waiting no longer than the host's shutdown
    /// token: a write still running when it fires is cancelled, and its jobs stay Processing for
    /// StaleJobRecovery, the same as a crash in that window. Called once every worker of the group has
    /// stopped; a completion added after it is written inline (<see cref="AddAsync"/>). A job still
    /// outstanding then may finish once the host has disposed its services, when no scope can be created, so
    /// the context its completion needs is opened here.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // A write still retrying through an outage gives up FinalizingWriteRetry.StopBudget from now.
        _batch.Stopping();
        if (_availability.Outstanding > 0)
        {
            _lateBatch = _batch.OpenForLateCompletions(out _lateScope);
        }

        lock (_stopGate)
        {
            _stopped = true;
        }

        _wake.Writer.TryComplete();
        if (_loop != null)
        {
            try
            {
                await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("A completion write was still running at shutdown; cancelling it");
                await _lifetime.CancelAsync().ConfigureAwait(false);
            }
        }

        // The final flush has a budget of its own, as the other drain pipelines do (rule 2.19): the host's
        // token may already have fired while the workers stopped, and cancelling the final write on it
        // would drop every completion still buffered.
        try
        {
            using var budget = new CancellationTokenSource(FinalizingWriteRetry.StopBudget, _timeProvider);
            var flushed = await _batch.FlushAsync(budget.Token);
            await AnnounceAsync(flushed, budget.Token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Final batch flush on shutdown failed");
        }
        finally
        {
            EndWrite();
        }
    }

    private void Wake() => _wake.Writer.TryWrite(true);

    // Only a buffer that holds completions is marked: an idle report on an empty buffer (every empty poll) would
    // otherwise mark the number the next burst's first buffer fills under, and a wake for any reason would then
    // write that buffer early. The wake stays: the loop re-checks the triggers.
    private void FlushIdleGroup()
    {
        if (_batch.HeldGeneration is { } generation)
        {
            MarkDue(generation);
        }

        Wake();
    }

    private async Task WakeWhenDueAsync(long generation)
    {
        try
        {
            await Task.Delay(_batch.FlushInterval, _timeProvider, _lifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shut down: the final flush has taken this buffer.
            return;
        }

        // By generation, not IsTimeElapsed: the timer and that clock are different sources, and the
        // timer may fire a hair early (rule 6.13). A buffer drained since then is not this timer's.
        MarkDue(generation);
        Wake();
    }

    // Keeps the newest generation marked due, so a late timer for a buffer already written cannot
    // overwrite the mark of the one filling now.
    private void MarkDue(long generation)
    {
        var current = Interlocked.Read(ref _dueGeneration);
        while (generation > current)
        {
            var seen = Interlocked.CompareExchange(ref _dueGeneration, generation, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    // Internal for CompletionBatchTests: whether a wake right now would write the buffer.
    internal bool IsDue() =>
        _batch.IsFull
        || (_availability.Outstanding == 0 && _availability.IsDrained)
        || _batch.Holds(Interlocked.Read(ref _dueGeneration));

    private async Task RunAsync()
    {
        while (await WaitForWakeAsync().ConfigureAwait(false))
        {
            _wake.Reader.TryRead(out _);

            // Several buffers may be due back to back: one filled while the last was being written.
            while (_batch.Count > 0 && IsDue())
            {
                await FlushSafelyAsync(_batch, _lifetimeToken).ConfigureAwait(false);
            }
        }
    }

    // False when the flusher stops, or is cancelled at shutdown.
    private async Task<bool> WaitForWakeAsync()
    {
        try
        {
            return await _wake.Reader.WaitToReadAsync(_lifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task FlushSafelyAsync(CompletionBatch batch, CancellationToken cancellationToken)
    {
        try
        {
            var timed = DispatcherDiagnostics.FlushDuration.Enabled;
            var start = 0L;
            if (timed)
            {
                // Opt-in timings (DispatcherDiagnostics). Read before the drain; a completion added in
                // between lands in this flush and is counted with it.
                start = Stopwatch.GetTimestamp();
                DispatcherDiagnostics.FlushSize.Record(batch.Count, _diagnosticsTag);
                if (Interlocked.Exchange(ref _bufferStartedAt, 0) is var startedAt && startedAt != 0)
                {
                    DispatcherDiagnostics.FlushAge.Record(DispatcherDiagnostics.Since(startedAt), _diagnosticsTag);
                }
            }

            var flushed = await batch.FlushAsync(cancellationToken);
            if (timed)
            {
                DispatcherDiagnostics.FlushDuration.Record(DispatcherDiagnostics.Since(start), _diagnosticsTag);
            }

            await AnnounceAsync(flushed, cancellationToken);
        }
        catch (Exception ex)
        {
            // The drained jobs stay Processing; StaleJobRecovery requeues them.
            _logger.LogError(ex, "Failed to flush completion batch");
        }
        finally
        {
            EndWrite();
        }
    }

    // What the flush took goes with the wake, as in WarpWorkerService (rule 6.11).
    private async Task AnnounceAsync(FlushedJobs flushed, CancellationToken cancellationToken)
    {
        _signals.SignalJobsFinalized(flushed.Parents, flushed.Settled);
        await NotificationDispatch.FireAsync(
            _notificationTransport,
            [new Notification(NotificationKind.JobFinalized, FinalizedParentsPayload.Encode(flushed.Parents, flushed.Settled))],
            cancellationToken);

        // Jobs a stopping worker handed back without running them (NeverStartedHandBack): a row modified into
        // Enqueued is announced by its writer (rule 6.3). Not through the token: the host has stopped by then.
        if (flushed.HandedBackQueues is { Count: > 0 } queues)
        {
            await NotificationDispatch.DispatchAsync(
                [.. queues.Select(x => new Notification(NotificationKind.JobEnqueued, x))],
                _signals,
                _notificationTransport,
                CancellationToken.None);
        }
    }
}
