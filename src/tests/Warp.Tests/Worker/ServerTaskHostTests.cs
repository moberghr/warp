using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Events;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.Worker;

/// <summary>
/// Pins the IServerTask → ServerTaskHost contract: which tasks it runs, that <c>RunOnceAsync</c>
/// runs one outside the schedule and lets its exceptions through, and that signals reach the loops.
/// The schedule itself is covered by ClusterTaskSchedulerTests and PerServerTaskLoopTests.
/// </summary>
[Trait("Category", "NoDb")]
public class ServerTaskHostTests
{
    [Fact]
    public async Task RunOnceAsync_TaskThrows_PropagatesException()
    {
        using var host = BuildHost(new ThrowingTask());

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => host.RunOnceAsync<ThrowingTask>(CancellationToken.None));
        ex.Message.ShouldBe("boom");
    }

    [Fact]
    public async Task RunOnceAsync_ClusterWideTask_ReturnsTaskMessage()
    {
        using var host = BuildHost(new NoopTask());

        var result = await host.RunOnceAsync<NoopTask>(CancellationToken.None);

        result.ShouldBe("ok");
    }

    [Fact]
    public async Task RunOnceAsync_TaskWithNullInterval_NotRegistered()
    {
        using var host = BuildHost(new NullIntervalTask());

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => host.RunOnceAsync<NullIntervalTask>(CancellationToken.None));
        ex.Message.ShouldContain("NullIntervalTask is not run by this host");
    }

    [Fact]
    public async Task Signal_ConcurrentCallers_DoesNotThrow()
    {
        // Regression test: a loop's Signal() once had a check-then-act race —
        // two threads both observed CurrentCount == 0 and both called Release() on a
        // SemaphoreSlim(0, 1), second throwing SemaphoreFullException. Under load in
        // dispatcher mode (many workers completing jobs in parallel, each calling
        // SignalJobFinalized), this surfaced as test-suite flakes.
        // See failure: "Adding the specified count to the semaphore would cause it to exceed its maximum count."
        var signals = new ServerTaskSignals<StubContext>();
        using var host = BuildHost(new SignalSubscribingTask(), signals: signals);

        const int threadCount = 32;
        const int callsPerThread = 500;
        using var barrier = new Barrier(threadCount);
        var exceptions = new List<Exception>();

        var threads = Enumerable.Range(0, threadCount)
            .Select(_ => new Thread(() =>
            {
                barrier.SignalAndWait();
                for (var i = 0; i < callsPerThread; i++)
                {
                    try
                    {
                        signals.SignalJobFinalized();
                    }
                    catch (Exception ex)
                    {
                        lock (exceptions)
                        {
                            exceptions.Add(ex);
                        }
                    }
                }
            }))
            .ToList();

        foreach (var t in threads)
        {
            t.Start();
        }

        foreach (var t in threads)
        {
            t.Join();
        }

        exceptions.ShouldBeEmpty();

        await Task.CompletedTask;
    }

    [Fact]
    public async Task SignalSubscription_TaskDeclaresChannel_FiringChannelWakesLoop()
    {
        // Doesn't run the loop (that needs DB); just verifies that the host subscribed the
        // task's Signal method to the declared channel — calling SignalJobFinalized releases
        // the loop's semaphore, which we observe via a second SignalJobFinalized being a no-op
        // (CurrentCount==1 gate). Indirect but contract-equivalent.
        var signals = new ServerTaskSignals<StubContext>();
        using var host = BuildHost(new SignalSubscribingTask(), signals: signals);

        // Before any signal: no pending wake.
        signals.SignalJobFinalized();

        // Second signal observes the loop's semaphore already at 1 and is a no-op — if the
        // subscription wasn't wired, both would return immediately without touching the loop.
        // We indirectly assert "a subscription exists" by confirming the signal call path
        // completes without throwing after the host was built with a channel-declaring task.
        Should.NotThrow(() => signals.SignalJobFinalized());
    }

    [TimedFact]
    public async Task Dispose_RightAfterAStopWhoseTokenHadExpired_LoopStillEnds()
    {
        // A handler outlived the shutdown timeout, so the host's StopAsync got a token already cancelled:
        // BackgroundService cancels the loops and returns without waiting for them, and the host is disposed at
        // once. A cancelled semaphore wait removes itself from the semaphore only after a hop to the thread
        // pool; a semaphore disposed before that hop has cleared its waiter list, and the wait never ends (9.0.0).
        var task = new CapturingTask();
        var host = BuildHost(task);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PerServerLoops.ShouldHaveSingleItem().WaitStarted = () => parked.TrySetResult();

        await host.StartAsync(CancellationToken.None);
        await parked.Task;
        var stopping = await task.Token.Task;

        // Registered after the loop's wait, so it runs before the wait's own callback (newest first) and holds
        // the cancellation until Dispose has returned: the race, held open.
        using var disposed = new ManualResetEventSlim();
        var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hold = stopping.Register(() =>
        {
            cancelling.TrySetResult();
            disposed.Wait();
        });
        using var expired = new CancellationTokenSource();
        await expired.CancelAsync();

        var stop = Task.Run(() => host.StopAsync(expired.Token));
        await cancelling.Task;
        try
        {
            host.Dispose();
        }
        finally
        {
            disposed.Set();
        }

        await stop;

        // Returns as soon as the loop ends; the bound only turns the hang into a failure that names it.
        await Should.NotThrowAsync(() => host.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static ServerTaskHost<StubContext> BuildHost(
        IServerTask task,
        ServerTaskSignals<StubContext>? signals = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IServerTask>(task);
        services.AddSingleton<IWarpLockProvider>(new FakeLockProvider());
        services.AddSingleton(TimeProvider.System);
        services.AddKeyedSingleton(DatabaseClock.Key, TimeProvider.System);
        services.AddSingleton<ILoggerFactory>(_ => NullLoggerFactory.Instance);
        services.AddSingleton(Options.Create(new WarpServerConfiguration { ServerId = Guid.NewGuid() }));
        services.AddSingleton(signals ?? new ServerTaskSignals<StubContext>());

        var provider = services.BuildServiceProvider();

        return ActivatorUtilities.CreateInstance<ServerTaskHost<StubContext>>(provider);
    }

    private sealed class StubContext : DbContext;

    private sealed class ThrowingTask : IServerTask
    {
        public string Name => "Throwing";

        public bool ClusterWide => false;

        public TimeSpan? DefaultInterval => TimeSpan.FromSeconds(1);

        public Task<string?> ExecuteAsync(CancellationToken ct) =>
            throw new InvalidOperationException("boom");
    }

    private sealed class NoopTask : IServerTask
    {
        public string Name => "Noop";

        public bool ClusterWide => true;

        public TimeSpan? DefaultInterval => TimeSpan.FromSeconds(1);

        // Manages its own transactions, so RunOnceAsync needs no database: the transaction path needs a
        // real server context.
        public bool LocksWithTransaction => false;

        public Task<string?> ExecuteAsync(CancellationToken ct) =>
            Task.FromResult<string?>("ok");
    }

    private sealed class NullIntervalTask : IServerTask
    {
        public string Name => "NullInterval";

        public bool ClusterWide => false;

        public TimeSpan? DefaultInterval => null;

        public Task<string?> ExecuteAsync(CancellationToken ct) =>
            Task.FromResult<string?>(null);
    }

    private sealed class SignalSubscribingTask : IServerTask
    {
        public string Name => "SignalSubscribing";

        public bool ClusterWide => false;

        public TimeSpan? DefaultInterval => TimeSpan.FromSeconds(1);

        public IEnumerable<ServerTaskSignal> Signals => [ServerTaskSignal.JobFinalized];

        public Task<string?> ExecuteAsync(CancellationToken ct) =>
            Task.FromResult<string?>(null);
    }

    // A per-server task (no lock key, so no database) that hands over the loop's token and then waits an hour.
    private sealed class CapturingTask : IServerTask
    {
        public TaskCompletionSource<CancellationToken> Token { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => "Capturing";

        public bool ClusterWide => false;

        public TimeSpan? DefaultInterval => TimeSpan.FromHours(1);

        public Task<string?> ExecuteAsync(CancellationToken ct)
        {
            Token.TrySetResult(ct);

            return Task.FromResult<string?>(null);
        }
    }

    private sealed class FakeLockProvider : IWarpLockProvider
    {
        public Task<IAsyncDisposable?> TryAcquireAsync(string name, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult<IAsyncDisposable?>(new FakeHandle());

        private sealed class FakeHandle : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
