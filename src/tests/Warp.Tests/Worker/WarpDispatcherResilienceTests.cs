using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Tests.Helpers;
using Warp.Worker;

namespace Warp.Tests.Worker;

// The dispatcher's own loop, with the claim mocked: the dispatcher-mode twin of WarpWorkerResilienceTests.
// What the loop does with claimed jobs is covered against a real database in WarpDispatcherUnclaimTests.
[Trait("Category", "NoDb")]
public class WarpDispatcherResilienceTests
{
    private static readonly TimeSpan Floor = TimeSpan.FromMilliseconds(10);

    [TimedFact]
    public async Task ExecuteAsync_ClaimThrows_KeepsRunningAndClaimsAgain()
    {
        // The first claim fails the way a dropped connection would. The loop must log it, wait the
        // floor interval and claim again. The backoff ceiling is 30s, so a second claim inside 2s
        // also shows the failure was not counted as an empty poll.
        var claims = 0;
        using var secondClaimSeen = new SemaphoreSlim(0, 1);
        var queries = MockClaim(() =>
        {
            if (Interlocked.Increment(ref claims) == 1)
            {
                throw new InvalidOperationException("connection lost");
            }

            if (claims == 2)
            {
                secondClaimSeen.Release();
            }

            return [];
        });

        await using var provider = BuildProvider(queries);
        using var dispatcher = CreateDispatcher(provider, new PauseStateHolder(), Guid.NewGuid());

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            var observed = await secondClaimSeen.WaitAsync(TimeSpan.FromSeconds(2), Xunit.TestContext.Current.CancellationToken);
            observed.ShouldBeTrue("the dispatcher stopped claiming after one failed claim");
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }

        // Stopping completes the channel, which is what lets the group's workers leave their read loop.
        await dispatcher.JobReader.Completion.WaitAsync(TimeSpan.FromSeconds(2), Xunit.TestContext.Current.CancellationToken);
    }

    [TimedFact]
    public async Task ExecuteAsync_WhileGroupIsPaused_DoesNotClaimUntilResumed()
    {
        using var claimSeen = new SemaphoreSlim(0, int.MaxValue);
        var queries = MockClaim(() =>
        {
            claimSeen.Release();

            return [];
        });

        var groupId = Guid.NewGuid();
        using var pauseState = new CountingPauseStateHolder();
        pauseState.Update(serverPaused: false, new Dictionary<Guid, bool> { [groupId] = true });

        await using var provider = BuildProvider(queries);
        using var dispatcher = CreateDispatcher(provider, pauseState, groupId);

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            // The loop checks its pause state before every claim, one pass after another: once it has seen
            // the group paused three times, any claim in between would already have been counted.
            for (var i = 0; i < 3; i++)
            {
                (await pauseState.PausedChecks.WaitAsync(TimeSpan.FromSeconds(2), Xunit.TestContext.Current.CancellationToken)).ShouldBeTrue("the dispatcher stopped checking its pause state");
            }

            claimSeen.CurrentCount.ShouldBe(0, "a paused group must not claim jobs");

            pauseState.Update(serverPaused: false, new Dictionary<Guid, bool> { [groupId] = false });

            var claimedAfterResume = await claimSeen.WaitAsync(TimeSpan.FromSeconds(2), Xunit.TestContext.Current.CancellationToken);
            claimedAfterResume.ShouldBeTrue("the dispatcher did not start claiming after the group was resumed");
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    [TimedFact]
    public async Task ExecuteAsync_GroupPausedAfterAFullClaim_ReportsTheGroupIdleOnceNothingIsOutstanding()
    {
        // Rule 6.13: a paused group claims nothing, so the jobs it still runs are its last for now and their
        // completions must not wait for the interval timer. Its last claim was FULL (one job for one worker), so
        // only the pause can make it idle; the claim count proves no short claim did it instead.
        var claims = 0;
        var queries = MockClaim(() => Interlocked.Increment(ref claims) == 1
            ? [new Job { Id = Guid.NewGuid(), Kind = JobKind.Job, Type = "t", Message = "{}", Queue = "default" }]
            : []);

        var groupId = Guid.NewGuid();
        using var pauseState = new CountingPauseStateHolder();
        await using var provider = BuildProvider(queries);
        using var dispatcher = CreateDispatcher(provider, pauseState, groupId);
        using var idle = new SemaphoreSlim(0);
        dispatcher.Availability.OnIdle(() => idle.Release());

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            // The job is in the channel (delivered after the claim was reported) and nobody reads it.
            (await dispatcher.JobReader.WaitToReadAsync(Xunit.TestContext.Current.CancellationToken)).ShouldBeTrue();
            dispatcher.Availability.IsDrained.ShouldBeFalse("a full claim leaves the group busy");

            // Act — pause first, then the job's worker hands its slot back, which wakes the dispatcher.
            pauseState.Update(serverPaused: false, new Dictionary<Guid, bool> { [groupId] = true });
            dispatcher.Availability.Release();

            // Assert
            (await idle.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken)).ShouldBeTrue("the paused group was never reported idle");
            dispatcher.Availability.IsDrained.ShouldBeTrue();
            Volatile.Read(ref claims).ShouldBe(1);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    private static Mock<IWarpSqlQueries<TestContext>> MockClaim(Func<List<Job>> claim)
    {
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
            .Returns(() => Task.FromResult(claim()));

        return queries;
    }

    private static ServiceProvider BuildProvider(Mock<IWarpSqlQueries<TestContext>> queries)
    {
        var services = new ServiceCollection();
        services.AddSingleton(queries.Object);
        services.AddSingleton<IWarpServerContext>(new InMemoryServerContext());

        return services.BuildServiceProvider();
    }

    private static WarpDispatcher<TestContext> CreateDispatcher(ServiceProvider provider, PauseStateHolder pauseState, Guid groupId) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WarpDispatcher<TestContext>>.Instance,
            Options.Create(new WarpServerConfiguration()),
            new WorkerGroupConfiguration
            {
                WorkerCount = 1,
                Queues = ["default"],
                PollingInterval = Floor,
                MaxPollingInterval = TimeSpan.FromSeconds(30),
                PollingIntervalFactor = 2.0,
            },
            TimeProvider.System,
            pauseState,
            groupId,
            new DispatcherRegistry(),
            new ServerTaskSignals<TestContext>(),
            TestTasks.NullTransport);

    // Releases PausedChecks each time a check answers "paused".
    private sealed class CountingPauseStateHolder : PauseStateHolder, IDisposable
    {
        public SemaphoreSlim PausedChecks { get; } = new(0);

        public override bool IsPaused(Guid? workerGroupId)
        {
            var paused = base.IsPaused(workerGroupId);
            if (paused)
            {
                PausedChecks.Release();
            }

            return paused;
        }

        public void Dispose() => PausedChecks.Dispose();
    }
}
