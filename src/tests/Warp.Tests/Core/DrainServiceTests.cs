using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.Buffering;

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

        var drain = DrainService<int>.DrainRemainingAsync(
            queue.Reader,
            (_, ct) => Task.Delay(Timeout.Infinite, ct),
            TimeSpan.FromMilliseconds(250),
            batchSize: 10);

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
            TimeSpan.FromSeconds(5),
            batchSize: 2);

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

    // Signals when the loop starts its window wait, so a test advances the clock only once the timer exists.
    private sealed class SignallingTimeProvider : FakeTimeProvider
    {
        public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            TimerCreated.TrySetResult();

            return timer;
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
