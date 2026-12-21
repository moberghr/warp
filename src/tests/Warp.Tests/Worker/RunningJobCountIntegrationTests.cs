using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Worker;

// #560: the dashboard's Processing count is the job table's Processing rows, which hold more than the jobs whose
// handler is running: a job prefetched into the dispatcher's channel (Processing from its claim, no worker has started
// it) and, for a moment, a finished job waiting for its group's completion batch. So the count can pass the number of
// workers. The heartbeat now reports each server's running handlers from its running-job monitors, and the status
// carries their sum. The heartbeat is driven by hand (HealthCheckInterval = null), so each reading is deterministic.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class RunningJobCountIntegrationTestsBase : IntegrationTestBase
{
    protected RunningJobCountIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task GetWarpStatus_JobPrefetchedBehindTheOnlyWorker_CountsTwoProcessingAndOneRunning()
    {
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(barrier);
        var publisher = server.CreatePublisher();
        await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(Ct);
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue();

        // Claimed into the channel behind the pinned worker: Processing, and not started.
        var prefetched = await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(Ct);
        await server.WaitForJobState(prefetched, State.Processing);
        await server.RunHeartbeatOnceAsync(Ct);

        var status = await new DashboardStatsService<TestContext>(server.CreateContext(), TimeProvider.System).GetWarpStatus();

        // One worker: the job table says two, the handlers running say one.
        status.Processing.ShouldBe(2);
        status.RunningJobs.ShouldBe(1);

        barrier.CanFinish.Release(2);
        await server.WaitForCompletion();
    }

    [TimedFact]
    public async Task GetWarpStatus_HandlerReturnedSinceTheLastBeat_ReportsNoneRunning()
    {
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(barrier);
        var publisher = server.CreatePublisher();
        await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(Ct);
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue();
        await server.RunHeartbeatOnceAsync(Ct);
        barrier.CanFinish.Release();
        await server.WaitForCompletion();
        await server.RunHeartbeatOnceAsync(Ct);

        var status = await new DashboardStatsService<TestContext>(server.CreateContext(), TimeProvider.System).GetWarpStatus();

        // The count changed since the beat that wrote 1, so the next beat wrote it again.
        status.RunningJobs.ShouldBe(0);
    }

    [TimedFact]
    public async Task StopAsync_ServerThatReportedItsRunningJobs_RemovesTheGaugeWithTheServer()
    {
        var server = await StartAsync(new BarrierSignal());
        await server.RunHeartbeatOnceAsync(Ct);
        (await CountGaugesAsync()).ShouldBe(1);

        await server.DisposeAsync();

        (await CountGaugesAsync()).ShouldBe(0);
    }

    private Task<WarpTestServer> StartAsync(BarrierSignal barrier) =>
        WarpTestServer.StartAsync(
            Fixture,
            config =>
            {
                config.UseDispatcher = true;
                config.WorkerCount = 1;
                config.PrefetchCount = 1;
                config.HealthCheckInterval = null;
            },
            services => services.AddSingleton(barrier));

    private async Task<int> CountGaugesAsync()
    {
        await using var context = Fixture.CreateContext();

        return await context.Set<Statistic>()
            .Where(x => x.Key.StartsWith(ServerGaugeKeys.Prefix))
            .CountAsync(Ct);
    }
}
