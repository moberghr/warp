using System.Threading.Channels;
using Microsoft.Extensions.Hosting;

namespace Warp.Core.Buffering;

/// <summary>
/// The reader side of a lossy in-process pipeline: one background loop that waits for items, takes up
/// to <see cref="BatchSize"/> at a time and hands them to <see cref="FlushAsync"/>. Holds no thread while
/// idle. Subclasses supply the reader and the flush; the loop and the shutdown drain are written once here.
/// <para>
/// Shutdown: stop accepting new items (<see cref="CompleteWriting"/>), let the flush in flight finish, then
/// drain what is still queued, all within one <see cref="ShutdownDrainBudget"/>. Every flush gets a token
/// that only the budget (or Dispose) cancels, never the host's shutdown token, so graceful shutdown can discard neither
/// the batch being written nor the queued tail, and a hung database or transport cannot hang shutdown
/// either. What is left when the budget runs out is dropped:
/// these pipelines carry diagnostics and wake-ups, not an audit trail.
/// </para>
/// <para>
/// <see cref="FlushAsync"/> must not throw: an exception escaping it ends the loop and, with the
/// default host settings, stops the host. Log and drop instead.
/// </para>
/// <para>
/// Public because subclasses live in packages that compose against Core's public API only (§0.5).
/// </para>
/// </summary>
public abstract class DrainService<TItem> : BackgroundService
{
    // Cancels the loop's flush: when the shutdown budget runs out, or on Dispose. Not when the host stops: the
    // batch has left the queue, so a flush cancelled then was lost. Never disposed: it has no timer, and a loop
    // the host gave up on may still use its token.
#pragma warning disable S2930 // see above
    private readonly CancellationTokenSource _flushCancellation = new();
#pragma warning restore S2930

    /// <summary>The single reader of the pipeline's queue.</summary>
    protected abstract ChannelReader<TItem> Reader { get; }

    /// <summary>The most items handed to one <see cref="FlushAsync"/> call.</summary>
    protected abstract int BatchSize { get; }

    /// <summary>How long the shutdown drain may take in total, flushes included.</summary>
    protected abstract TimeSpan ShutdownDrainBudget { get; }

    /// <summary>
    /// How long the loop waits, once items are present, before taking a batch, so items arriving close
    /// together share one flush instead of each flush taking only what arrived during the previous one.
    /// Zero (the default) takes the batch as soon as items are present. The wait is skipped when a full
    /// batch is already queued, and never happens while the queue is empty.
    /// </summary>
    protected virtual TimeSpan BatchWindow => TimeSpan.Zero;

    /// <summary>The clock the <see cref="BatchWindow"/> wait runs on.</summary>
    protected virtual TimeProvider Clock => TimeProvider.System;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        CompleteWriting();

        using var budget = new CancellationTokenSource(ShutdownDrainBudget);
        await using var cutOff = budget.Token.Register(_flushCancellation.Cancel);

        // Everything below waits on the flush token, not on the budget's own: once the budget has run out, the drain
        // must already see it cancelled.
        var flushToken = _flushCancellation.Token;

        // base.StopAsync signals stoppingToken and awaits ExecuteAsync, so the loop has stopped reading
        // before the drain below starts (the queue has a single reader). The flush token bounds that wait too: a
        // flush may ignore its cancellation, and the host's token may never fire.
        using (var giveUp = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, flushToken))
        {
            await base.StopAsync(giveUp.Token);
        }

        // Unless the host gave up first (its token is spent): then wait here, as long as the budget lasts.
        if (ExecuteTask is { IsCompleted: false } loop)
        {
            await loop.WaitAsync(flushToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await DrainRemainingAsync(Reader, FlushAsync, BatchSize, flushToken);
    }

    public override void Dispose()
    {
        _flushCancellation.Cancel();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Drains <paramref name="reader"/> in batches until it is empty or <paramref name="budget"/> is
    /// cancelled. Static so tests can prove the budget bounds a hanging flush without a host or a database.
    /// </summary>
    internal static async Task DrainRemainingAsync(
        ChannelReader<TItem> reader,
        Func<List<TItem>, CancellationToken, Task> flush,
        int batchSize,
        CancellationToken budget)
    {
        while (!budget.IsCancellationRequested)
        {
            var batch = TakeBatch(reader, batchSize);
            if (batch.Count == 0)
            {
                return;
            }

            try
            {
                // Bounded here too: a flush that ignores its cancellation is left running, as the loop's is.
                await flush(batch, budget).WaitAsync(budget);
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                // Budget elapsed mid-flush: stop draining, whatever the flush does with the cancellation.
                return;
            }
        }
    }

    /// <summary>Stops the queue accepting new items. Called first thing at shutdown.</summary>
    protected abstract void CompleteWriting();

    /// <summary>Handles one batch. Must not throw (see the class remarks).</summary>
    protected abstract Task FlushAsync(List<TItem> batch, CancellationToken cancellationToken);

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await Reader.WaitToReadAsync(stoppingToken))
                {
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!await WaitForBatchWindowAsync(stoppingToken))
            {
                // Stopped mid-window: the shutdown drain in StopAsync flushes what is queued, with its
                // budget token rather than the already-cancelled stopping token.
                return;
            }

            var batch = TakeBatch(Reader, BatchSize);
            if (batch.Count > 0)
            {
                try
                {
                    await FlushAsync(batch, _flushCancellation.Token);
                }
                catch (OperationCanceledException) when (_flushCancellation.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    // Returns false when the host stopped during the window.
    private async Task<bool> WaitForBatchWindowAsync(CancellationToken stoppingToken)
    {
        var window = BatchWindow;
        if (window <= TimeSpan.Zero || (Reader.CanCount && Reader.Count >= BatchSize))
        {
            return true;
        }

        try
        {
            await Task.Delay(window, Clock, stoppingToken);

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static List<TItem> TakeBatch(ChannelReader<TItem> reader, int batchSize)
    {
        var batch = new List<TItem>();
        while (batch.Count < batchSize && reader.TryRead(out var item))
        {
            batch.Add(item);
        }

        return batch;
    }
}
