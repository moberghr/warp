using System.Threading.Channels;
using Shouldly;
using Warp.Core.Buffering;
using Warp.Tests.Helpers;

namespace Warp.Tests.Core;

// DrainQueue + DrainService are the one queue-and-drain model behind the adapter, endpoint and
// client-event recorders and the enqueue-notification relay, so the shutdown-drain contract is tested
// once here instead of per pipeline. Plain ints: the drain does not care what it carries.
[Trait("Category", "NoDb")]
public class DrainServiceTests
{
    [TimedFact]
    public async Task DrainRemaining_FlushHangs_ReturnsWithinBudget()
    {
        // A flush that honours its token but otherwise never completes: the unreachable-database shape.
        // The budget must bound the in-flight flush, not only the check between batches.
        var queue = new DrainQueue<int>(16);
        queue.TryAdd(1).ShouldBeTrue();
        queue.Complete();

        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        var drain = DrainService<int>.DrainRemainingAsync(
            queue.Reader,
            (_, ct) => Task.Delay(Timeout.Infinite, ct),
            batchSize: 10,
            budget.Token);

        await drain.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
    }

    [TimedFact]
    public async Task DrainRemaining_SmallBatchSize_FlushesEveryItemInBatches()
    {
        var queue = new DrainQueue<int>(16);
        queue.TryAdd(1).ShouldBeTrue();
        queue.TryAdd(2).ShouldBeTrue();
        queue.TryAdd(3).ShouldBeTrue();
        queue.Complete();
        var batches = new List<List<int>>();

        await DrainService<int>.DrainRemainingAsync(
            queue.Reader,
            (batch, _) =>
            {
                batches.Add(batch);

                return Task.CompletedTask;
            },
            batchSize: 2,
            CancellationToken.None);

        batches.Select(x => x.Count).ShouldBe([2, 1]);
        batches.SelectMany(x => x).ShouldBe([1, 2, 3]);
    }

    [TimedFact]
    public void TryAdd_QueueFull_ReturnsFalse()
    {
        var queue = new DrainQueue<int>(1);

        queue.TryAdd(1).ShouldBeTrue();
        queue.TryAdd(2).ShouldBeFalse();
    }

    [TimedFact]
    public void TryAdd_AfterComplete_ReturnsFalse()
    {
        var queue = new DrainQueue<int>(4);
        queue.Complete();

        queue.TryAdd(1).ShouldBeFalse();
    }

    [TimedFact]
    public async Task Loop_ZeroWindow_FlushesWithoutWaitingForTheClock()
    {
        await using var drain = new TestDrain(TimeSpan.Zero, batchSize: 10);
        await drain.StartAsync(CancellationToken.None);

        drain.Queue.TryAdd(1).ShouldBeTrue();

        (await drain.NextFlushAsync()).ShouldBe([1]);
        drain.FakeClock.TimerCreated.Task.IsCompleted.ShouldBeFalse();
    }

    [TimedFact]
    public async Task Loop_ItemsArriveWithinWindow_FlushesThemTogether()
    {
        await using var drain = new TestDrain(TimeSpan.FromMilliseconds(250), batchSize: 10);
        await drain.StartAsync(CancellationToken.None);
        drain.Queue.TryAdd(1).ShouldBeTrue();
        await drain.FakeClock.TimerCreated.Task.WaitAsync(Xunit.TestContext.Current.CancellationToken);
        drain.Queue.TryAdd(2).ShouldBeTrue();

        drain.FakeClock.Advance(TimeSpan.FromMilliseconds(250));

        (await drain.NextFlushAsync()).ShouldBe([1, 2]);
    }

    [TimedFact]
    public async Task Loop_FullBatchQueued_SkipsTheWindow()
    {
        await using var drain = new TestDrain(TimeSpan.FromMilliseconds(250), batchSize: 2);
        drain.Queue.TryAdd(1).ShouldBeTrue();
        drain.Queue.TryAdd(2).ShouldBeTrue();

        await drain.StartAsync(CancellationToken.None);

        (await drain.NextFlushAsync()).ShouldBe([1, 2]);
        drain.FakeClock.TimerCreated.Task.IsCompleted.ShouldBeFalse();
    }

    [TimedFact]
    public async Task Stop_DuringWindow_StillFlushesQueuedItems()
    {
        await using var drain = new TestDrain(TimeSpan.FromMilliseconds(250), batchSize: 10);
        await drain.StartAsync(CancellationToken.None);
        drain.Queue.TryAdd(1).ShouldBeTrue();
        await drain.FakeClock.TimerCreated.Task.WaitAsync(Xunit.TestContext.Current.CancellationToken);

        await drain.StopAsync(CancellationToken.None);

        drain.Flushed.ShouldHaveSingleItem().ShouldBe([1]);
    }

    [TimedFact]
    public async Task Stop_Idle_NeitherWaitsNorFlushes()
    {
        await using var drain = new TestDrain(TimeSpan.FromMilliseconds(250), batchSize: 10);
        await drain.StartAsync(CancellationToken.None);

        await drain.StopAsync(CancellationToken.None);

        drain.Flushed.ShouldBeEmpty();
        drain.FakeClock.TimerCreated.Task.IsCompleted.ShouldBeFalse();
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_FlushInFlight_LetsItFinishThenFlushesTheRest(bool hostTokenSpent)
    {
        // The batch in flight has left the queue, so cancelling its flush loses it. With the host's token spent the
        // base stop does not wait for the loop, and the drain must still not run beside it.
        await using var drain = new PinnedDrain(TimeSpan.FromSeconds(5));
        await drain.StartAsync(CancellationToken.None);
        drain.Queue.TryAdd(1).ShouldBeTrue();
        var flushToken = await drain.FlushStarted.Task.WaitAsync(Xunit.TestContext.Current.CancellationToken);
        drain.Queue.TryAdd(2).ShouldBeTrue();

        var stopping = drain.StopAsync(new CancellationToken(hostTokenSpent));

        flushToken.IsCancellationRequested.ShouldBeFalse();
        drain.Flushed.ShouldBeEmpty();
        drain.CanFinish.Release(2);
        await stopping;
        drain.Flushed.ShouldBe([1, 2]);
    }

    [TimedFact]
    public async Task Stop_FlushInFlightHangs_IsCancelledWhenTheBudgetRunsOut()
    {
        await using var drain = new PinnedDrain(TimeSpan.FromMilliseconds(250));
        await drain.StartAsync(CancellationToken.None);
        drain.Queue.TryAdd(1).ShouldBeTrue();
        await drain.FlushStarted.Task.WaitAsync(Xunit.TestContext.Current.CancellationToken);

        await drain.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);

        drain.Flushed.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task Stop_FlushInFlightIgnoresItsToken_ReturnsWhenTheBudgetRunsOut()
    {
        // The host's token never fires here, so only the budget can end the wait for the loop.
        await using var drain = new PinnedDrain(TimeSpan.FromMilliseconds(250), ignoresToken: true);
        await drain.StartAsync(CancellationToken.None);
        drain.Queue.TryAdd(1).ShouldBeTrue();
        await drain.FlushStarted.Task.WaitAsync(Xunit.TestContext.Current.CancellationToken);

        try
        {
            await drain.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
        }
        finally
        {
            drain.CanFinish.Release();
        }
    }

    [TimedFact]
    public async Task Stop_DrainFlushIgnoresItsToken_ReturnsWhenTheBudgetRunsOut()
    {
        // Never started, so the flush is the shutdown drain's, not the loop's.
        await using var drain = new PinnedDrain(TimeSpan.FromMilliseconds(250), ignoresToken: true);
        drain.Queue.TryAdd(1).ShouldBeTrue();

        try
        {
            await drain.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
        }
        finally
        {
            drain.CanFinish.Release();
        }
    }

    [TimedFact]
    public async Task Dispose_DuringTheShutdownDrain_CancelsItsFlush()
    {
        // Never started, so the flush is the drain's and not the loop's. The budget is far beyond the wait.
        await using var drain = new PinnedDrain(TimeSpan.FromMinutes(1));
        drain.Queue.TryAdd(1).ShouldBeTrue();
        var stopping = drain.StopAsync(CancellationToken.None);
        var flushToken = await drain.FlushStarted.Task.WaitAsync(Xunit.TestContext.Current.CancellationToken);

        drain.DisposeWithoutStopping();

        try
        {
            await stopping.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);

            // The drain gives up on the flush as soon as its token is cancelled, but the flush leaves its
            // semaphore wait only after a hop to the thread pool (§2.22). Release before it has, and the release
            // completes the very wait that was cancelled.
            (await drain.FlushEnded.Task.WaitAsync(Xunit.TestContext.Current.CancellationToken)).ShouldBeFalse();
        }
        finally
        {
            drain.CanFinish.Release();
        }

        flushToken.IsCancellationRequested.ShouldBeTrue();
        drain.Flushed.ShouldBeEmpty();
    }

    // Holds every flush until it is released or, unless it ignores it, its token is cancelled.
    private sealed class PinnedDrain(TimeSpan budget, bool ignoresToken = false) : DrainService<int>, IAsyncDisposable
    {
        public DrainQueue<int> Queue { get; } = new(16);

        public SemaphoreSlim CanFinish { get; } = new(0);

        public TaskCompletionSource<CancellationToken> FlushStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<int> Flushed { get; } = [];

        // True once a flush has added its batch, false once one has ended without doing so.
        public TaskCompletionSource<bool> FlushEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override ChannelReader<int> Reader => Queue.Reader;

        protected override int BatchSize => 1;

        protected override TimeSpan ShutdownDrainBudget => budget;

        public async ValueTask DisposeAsync()
        {
            await StopAsync(CancellationToken.None);
            Dispose();
        }

        // As a host disposes a service whose stop it gave up on.
        public void DisposeWithoutStopping() => Dispose();

        protected override void CompleteWriting() => Queue.Complete();

        protected override async Task FlushAsync(List<int> batch, CancellationToken cancellationToken)
        {
            FlushStarted.TrySetResult(cancellationToken);
            var flushed = false;
            try
            {
                await CanFinish.WaitAsync(ignoresToken ? CancellationToken.None : cancellationToken);
                Flushed.AddRange(batch);
                flushed = true;
            }
            finally
            {
                FlushEnded.TrySetResult(flushed);
            }
        }
    }

    private sealed class TestDrain : DrainService<int>, IAsyncDisposable
    {
        private readonly TimeSpan _window;
        private readonly int _batchSize;
        private readonly Channel<List<int>> _flushes = Channel.CreateUnbounded<List<int>>();
        private readonly List<List<int>> _flushed = [];

        public TestDrain(TimeSpan window, int batchSize)
        {
            _window = window;
            _batchSize = batchSize;
        }

        public DrainQueue<int> Queue { get; } = new(16);

        public SignallingTimeProvider FakeClock { get; } = new();

        public IReadOnlyList<List<int>> Flushed
        {
            get
            {
                lock (_flushed)
                {
                    return [.. _flushed];
                }
            }
        }

        protected override ChannelReader<int> Reader => Queue.Reader;

        protected override int BatchSize => _batchSize;

        protected override TimeSpan ShutdownDrainBudget => TimeSpan.FromSeconds(5);

        protected override TimeSpan BatchWindow => _window;

        protected override TimeProvider Clock => FakeClock;

        public async Task<List<int>> NextFlushAsync() => await _flushes.Reader.ReadAsync(Xunit.TestContext.Current.CancellationToken);

        public async ValueTask DisposeAsync()
        {
            await StopAsync(CancellationToken.None);
            Dispose();
        }

        protected override void CompleteWriting() => Queue.Complete();

        protected override Task FlushAsync(List<int> batch, CancellationToken cancellationToken)
        {
            lock (_flushed)
            {
                _flushed.Add(batch);
            }

            _flushes.Writer.TryWrite(batch);

            return Task.CompletedTask;
        }
    }
}
