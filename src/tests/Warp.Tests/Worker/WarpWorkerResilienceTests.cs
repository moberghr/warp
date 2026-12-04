using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Warp.Core.Events;
using Warp.Tests.Helpers;
using Warp.Worker;

namespace Warp.Tests.Worker;

[Trait("Category", "NoDb")]
public class WarpWorkerResilienceTests
{
    // Two arms of the poll loop: any exception, and the optimistic-concurrency one a worker gets when
    // another server won the row, which is routine and handled (and logged) separately.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_WhenFetchThrows_LogsAndContinuesPolling(bool lostTheRowToAnotherWorker)
    {
        // Regression for PR #123 review F2 + align with WarpDispatcher: WarpWorker had no
        // try/catch in its poll loop, so a single exception from GetAndProcessJob silently
        // terminated the BackgroundService. WarpDispatcher already caught and continued —
        // aligning the two ensures both background services survive transient failures.
        var callCount = 0;
        using var reachedSteadyState = new SemaphoreSlim(0, 1);

        var mockService = new Mock<IWarpWorkerService>();
        mockService.Setup(x => x.GetAndProcessJob(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken _) =>
            {
                var count = Interlocked.Increment(ref callCount);
                if (count == 1)
                {
                    throw lostTheRowToAnotherWorker
                        ? new DbUpdateConcurrencyException("another worker won the row")
                        : new InvalidOperationException("simulated transient DB failure");
                }

                if (count == 3)
                {
                    reachedSteadyState.Release();
                }

                return Task.FromResult(false);
            });

        var groupConfig = new WorkerGroupConfiguration
        {
            PollingInterval = TimeSpan.FromMilliseconds(50),
            MaxPollingInterval = TimeSpan.FromMilliseconds(200),
            PollingIntervalFactor = 2.0,
        };

        var worker = new WarpWorker<TestContext>(
            mockService.Object,
            NullLogger<WarpWorker<TestContext>>.Instance,
            groupConfig,
            new PauseStateHolder(),
            TimeProvider.System,
            Guid.NewGuid(),
            TestTasks.NullSignals);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await worker.StartAsync(cts.Token);

        var reached = await reachedSteadyState.WaitAsync(TimeSpan.FromSeconds(3), Xunit.TestContext.Current.CancellationToken);

        await worker.StopAsync(CancellationToken.None);

        reached.ShouldBeTrue("worker should continue polling after an exception; pre-fix it silently terminates");
        callCount.ShouldBeGreaterThanOrEqualTo(3);
    }

    [TimedFact]
    public async Task ExecuteAsync_AfterProcessingJob_ResetsBackoffToFloor()
    {
        // Regression coverage for PR #123 review F5: pins the reset of currentDelay after a
        // successful poll in WarpWorker.ExecuteAsync (the backoff math itself is PollingBackoffTests').
        //
        // The worker waits with SemaphoreSlim.WaitAsync(delay, ct), which runs on the wall clock and
        // ignores TimeProvider, so a FakeTimeProvider cannot drive it. Timing the gap between two polls
        // measured the runner's scheduler instead (a 20 ms wait once took 106 ms on CI). This version
        // does not time anything:
        //   * The JobEnqueued signal ends a wait without touching currentDelay, so firing it from inside
        //     an empty poll ramps the backoff to the cap without any real waiting.
        //   * floor * factor is 10 ms and the cap is 100 s. With the reset, the empty poll after the
        //     success asks for 10 ms; without it, it asks for the cap and the next poll cannot arrive
        //     within the test at all. The two outcomes are 10,000x apart, not 5x.
        var signals = new ServerTaskSignals<TestContext>();
        var callCount = 0;
        using var sawCall8 = new SemaphoreSlim(0, 1);

        var mockService = new Mock<IWarpWorkerService>();
        mockService.Setup(x => x.GetAndProcessJob(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken _) =>
            {
                var n = Interlocked.Increment(ref callCount);

                // Calls 1 to 5 are empty and ramp currentDelay 10 ms -> 100 ms -> 1 s -> 10 s -> 100 s (the
                // cap); the signal fired here makes each of their waits return at once. Call 6 succeeds,
                // which is where the reset happens, and a success never waits. Call 7 is empty with no
                // signal, so call 8 only comes once the delay call 7 asked for has run out.
                if (n <= 5)
                {
                    signals.SignalJobEnqueued();
                }

                if (n == 8)
                {
                    sawCall8.Release();
                }

                return Task.FromResult(n == 6);
            });

        var groupConfig = new WorkerGroupConfiguration
        {
            PollingInterval = TimeSpan.FromMilliseconds(1),
            MaxPollingInterval = TimeSpan.FromSeconds(100),
            PollingIntervalFactor = 10.0,
        };

        var worker = new WarpWorker<TestContext>(
            mockService.Object,
            NullLogger<WarpWorker<TestContext>>.Instance,
            groupConfig,
            new PauseStateHolder(),
            TimeProvider.System,
            Guid.NewGuid(),
            signals);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            var saw = await sawCall8.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken);
            saw.ShouldBeTrue(
                $"the first empty poll after a success must wait from the floor (10 ms); the worker stopped at call {Volatile.Read(ref callCount)}, which means it asked for the 100 s cap and currentDelay was not reset");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }
}
