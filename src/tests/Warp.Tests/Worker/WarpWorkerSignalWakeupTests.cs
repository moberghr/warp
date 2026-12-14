using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Warp.Core.Events;
using Warp.Tests.Observability;
using Warp.Worker;

namespace Warp.Tests.Worker;

[Trait("Category", "NoDb")]
public class WarpWorkerSignalWakeupTests
{
    [TimedFact]
    public async Task ExecuteAsync_SignalJobEnqueued_BypassesBackoffWait()
    {
        // Pins the in-process wake-up contract: when a Publisher/MessageRouter/handler in the
        // same process commits an Enqueued row and SignalJobEnqueued fires, a bare worker
        // currently asleep on its polling backoff must wake on the next signal pulse rather
        // than waiting for the wall-clock interval to elapse. Without this, bursty workloads
        // wait up to MaxPollingInterval (often 30s+ with push enabled) between the job becoming
        // available and the worker noticing.
        //
        // Test shape: the polling interval is an hour, so a second fetch inside the test can only
        // come from the signal; nothing is timed (an earlier version compared a wall-clock gap with
        // a 10s wait and so measured the runner's scheduler).
        var fetchCount = 0;
        var firstWaitStarted = new TaskCompletionSource();
        using var secondFetchSeen = new SemaphoreSlim(0, 1);
        var signals = new ServerTaskSignals<TestContext>();

        var mockService = new Mock<IWarpWorkerService>();
        mockService.Setup(x => x.GetAndProcessJob(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken _) =>
            {
                if (Interlocked.Increment(ref fetchCount) == 1)
                {
                    // Signal that the worker has entered the post-fetch wait phase.
                    firstWaitStarted.TrySetResult();
                }
                else
                {
                    secondFetchSeen.Release();
                }

                return Task.FromResult(false);
            });

        var groupConfig = new WorkerGroupConfiguration
        {
            // Long enough that the wall clock cannot explain a second fetch within the test.
            PollingInterval = TimeSpan.FromHours(1),
            MaxPollingInterval = TimeSpan.FromHours(1),
            PollingIntervalFactor = 2.0,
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
            // Make sure the worker has actually entered the wait — otherwise SignalJobEnqueued
            // could fire before the subscription is wired and we'd be testing a different path.
            await firstWaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), Xunit.TestContext.Current.CancellationToken);

            signals.SignalJobEnqueued();

            var observed = await secondFetchSeen.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken);
            observed.ShouldBeTrue("SignalJobEnqueued must wake the worker; without it the next fetch is an hour away, so the signal subscription is not wired");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [TimedFact]
    public async Task Dispose_WhileWaitingOnItsBackoff_EndsTheLoop()
    {
        // A host disposed after a stop that ran out of time (a handler that ignores its token) disposes the worker while it
        // waits on its backoff; BackgroundService.Dispose cancels the wait's token. The worker used to dispose its wake
        // semaphore first, which left that wait pending forever, and the worker loop with it. A dispose that lands just
        // before the wait found the semaphore disposed instead and logged the failure, which the test also rules out.
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockService = new Mock<IWarpWorkerService>();
        mockService.Setup(x => x.GetAndProcessJob(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken _) =>
            {
                waiting.TrySetResult();

                return Task.FromResult(false);
            });
        var groupConfig = new WorkerGroupConfiguration
        {
            PollingInterval = TimeSpan.FromHours(1),
            MaxPollingInterval = TimeSpan.FromHours(1),
            PollingIntervalFactor = 2.0,
        };
        var logs = new CapturingLoggerProvider();
        var worker = new WarpWorker<TestContext>(
            mockService.Object,
            new CapturingLoggerFactory(logs).CreateLogger<WarpWorker<TestContext>>(),
            groupConfig,
            new PauseStateHolder(),
            TimeProvider.System,
            Guid.NewGuid(),
            new ServerTaskSignals<TestContext>());
        await worker.StartAsync(CancellationToken.None);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2), Xunit.TestContext.Current.CancellationToken);

        // Act
        worker.Dispose();

        // Assert
        await Should.NotThrowAsync(worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken));
        logs.Logs.Where(x => x.Level >= LogLevel.Warning).ShouldBeEmpty();
    }

    [TimedFact]
    public async Task ServerTaskSignals_JobEnqueuedSubscription_FiresOnSignalJobEnqueued()
    {
        // Belt-and-braces unit-level coverage for the new channel: independent of WarpWorker,
        // a JobEnqueued subscriber must be invoked when SignalJobEnqueued fires, and must NOT
        // be invoked by SignalMessageEnqueued or SignalJobFinalized (channels are disjoint).
        var signals = new ServerTaskSignals<TestContext>();
        var jobEnqueuedCount = 0;
        using var subscription = signals.Subscribe(ServerTaskSignal.JobEnqueued, () => Interlocked.Increment(ref jobEnqueuedCount));

        signals.SignalMessageEnqueued();
        signals.SignalJobFinalized();
        jobEnqueuedCount.ShouldBe(0, "JobEnqueued subscriber must not fire on other channels");

        signals.SignalJobEnqueued();
        signals.SignalJobEnqueued();
        jobEnqueuedCount.ShouldBe(2, "each SignalJobEnqueued must invoke every subscriber once");

        subscription.Dispose();
        signals.SignalJobEnqueued();
        jobEnqueuedCount.ShouldBe(2, "disposed subscription must stop receiving signals");
    }
}
