using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Events;
using Warp.Tests.Helpers;
using Warp.Tests.Observability;
using Warp.Worker;

namespace Warp.Tests.Worker;

[Trait("Category", "NoDb")]
public class WarpDispatcherSignalWakeupTests
{
    [TimedFact]
    public async Task ExecuteAsync_SignalJobEnqueued_BypassesBackoffWait()
    {
        // The dispatcher-mode twin of WarpWorkerSignalWakeupTests. A job enqueued in this process
        // must wake an idle dispatcher at once, the same as a bare worker (rule 2.9). The dispatcher
        // used to be woken only through DispatcherRegistry, which only the DB-push listener calls, so
        // without UseDatabasePush() it sat out its whole backoff first: the dispatcher benchmarks took
        // ~21 s to drain 1,000 jobs against ~2.3 s single-worker.
        //
        // The claim is mocked to return nothing, so the dispatcher backs off into an hour-long wait. The
        // test fires the signal mid-wait and requires the next claim within the test, which only the
        // signal can explain. Nothing is timed: an earlier version compared a wall-clock gap with a 10s
        // wait and so measured the runner's scheduler.
        var claims = 0;
        var firstWaitStarted = new TaskCompletionSource();
        using var secondClaimSeen = new SemaphoreSlim(0, 1);
        var signals = new ServerTaskSignals<TestContext>();

        var queries = new Mock<IWarpSqlQueries<TestContext>>();
        queries
            .Setup(x => x.ClaimEnqueuedJobsAsync(
                It.IsAny<DbContext>(),
                It.IsAny<string[]>(),
                It.IsAny<Guid>(),
                It.IsAny<DateTime>(),
                It.IsAny<int>(),
                It.IsAny<ClaimWatermark?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (Interlocked.Increment(ref claims) == 1)
                {
                    firstWaitStarted.TrySetResult();
                }
                else
                {
                    secondClaimSeen.Release();
                }

                return [];
            });

        var services = new ServiceCollection();
        services.AddSingleton(queries.Object);
        services.AddSingleton<IWarpServerContext>(new InMemoryServerContext());
        await using var provider = services.BuildServiceProvider();

        var groupConfig = new WorkerGroupConfiguration
        {
            WorkerCount = 1,
            Queues = ["default"],

            // Long enough that the wall clock cannot explain a second claim within the test.
            PollingInterval = TimeSpan.FromHours(1),
            MaxPollingInterval = TimeSpan.FromHours(1),
            PollingIntervalFactor = 2.0,
        };

        using var dispatcher = new WarpDispatcher<TestContext>(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WarpDispatcher<TestContext>>.Instance,
            Options.Create(new WarpServerConfiguration()),
            groupConfig,
            TimeProvider.System,
            new PauseStateHolder(),
            Guid.NewGuid(),
            new DispatcherRegistry(),
            signals,
            TestTasks.NullTransport);

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await firstWaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), Xunit.TestContext.Current.CancellationToken);

            signals.SignalJobEnqueued();

            var observed = await secondClaimSeen.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken);
            observed.ShouldBeTrue("SignalJobEnqueued must wake the dispatcher; without it the next claim is an hour away");
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    [TimedFact]
    public async Task Dispose_WhileWaitingOnItsBackoff_EndsTheLoop()
    {
        // A host disposed after a stop that ran out of time (a handler that ignores its token) disposes the dispatcher
        // while it waits on its backoff; BackgroundService.Dispose cancels the wait's token. The dispatcher used to
        // dispose its wake semaphore first, which left that wait pending forever, and the claim loop with it.
        var queries = new Mock<IWarpSqlQueries<TestContext>>();
        queries
            .Setup(x => x.ClaimEnqueuedJobsAsync(
                It.IsAny<DbContext>(),
                It.IsAny<string[]>(),
                It.IsAny<Guid>(),
                It.IsAny<DateTime>(),
                It.IsAny<int>(),
                It.IsAny<ClaimWatermark?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var services = new ServiceCollection();
        services.AddSingleton(queries.Object);
        services.AddSingleton<IWarpServerContext>(new InMemoryServerContext());
        await using var provider = services.BuildServiceProvider();
        var groupConfig = new WorkerGroupConfiguration
        {
            WorkerCount = 1,
            Queues = ["default"],
            PollingInterval = TimeSpan.FromHours(1),
            MaxPollingInterval = TimeSpan.FromHours(1),
            PollingIntervalFactor = 2.0,
        };
        var logs = new CapturingLoggerProvider();
        var dispatcher = new WarpDispatcher<TestContext>(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new CapturingLoggerFactory(logs).CreateLogger<WarpDispatcher<TestContext>>(),
            Options.Create(new WarpServerConfiguration()),
            groupConfig,
            TimeProvider.System,
            new PauseStateHolder(),
            Guid.NewGuid(),
            new DispatcherRegistry(),
            new ServerTaskSignals<TestContext>(),
            TestTasks.NullTransport);

        // The empty claim reports the group idle as its last step before the backoff wait. The dispose can still land just
        // before the wait: the dispatcher then found its semaphore disposed and logged the failure, which the test also
        // rules out.
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Availability.OnIdle(() => waiting.TrySetResult());
        await dispatcher.StartAsync(CancellationToken.None);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2), Xunit.TestContext.Current.CancellationToken);

        // Act
        dispatcher.Dispose();

        // Assert
        await Should.NotThrowAsync(dispatcher.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken));
        logs.Logs.Where(x => x.Level >= LogLevel.Warning).ShouldBeEmpty();
    }
}
