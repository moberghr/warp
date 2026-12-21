using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.Observability;

// The running-job gauges the heartbeat writes (#560): one Statistic row per server, read only for servers still
// registered, removed with a dead server, and kept off the Counters page.
[GenerateDatabaseTests]
public abstract class RunningJobsStatusTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected RunningJobsStatusTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task GetWarpStatus_TwoServersReportAndAGaugeOutlivedItsServer_SumsOnlyTheRegisteredServers()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await using (var ctx = _fixture.CreateContext())
        {
            ctx.Set<Server>().AddRange(NewServer(first, DateTime.UtcNow), NewServer(second, DateTime.UtcNow));
            ctx.Set<Statistic>().AddRange(
                new Statistic { Key = ServerGaugeKeys.RunningJobs(first), Value = 3 },
                new Statistic { Key = ServerGaugeKeys.RunningJobs(second), Value = 2 },
                new Statistic { Key = ServerGaugeKeys.RunningJobs(Guid.NewGuid()), Value = 7 });
            await ctx.SaveChangesAsync(Ct);
        }

        var status = await new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetWarpStatus();

        status.RunningJobs.ShouldBe(5);
        status.Servers.ShouldBe(2);
    }

    [TimedFact]
    public async Task GetWarpStatus_NoServerReports_RunningJobsIsNull()
    {
        await using (var ctx = _fixture.CreateContext())
        {
            ctx.Set<Server>().Add(NewServer(Guid.NewGuid(), DateTime.UtcNow));
            await ctx.SaveChangesAsync(Ct);
        }

        var status = await new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetWarpStatus();

        status.RunningJobs.ShouldBeNull();
    }

    [TimedFact]
    public async Task GetCounters_ServerRunningJobGauge_IsNotListed()
    {
        var id = Guid.NewGuid();
        await using (var ctx = _fixture.CreateContext())
        {
            ctx.Set<Server>().Add(NewServer(id, DateTime.UtcNow));
            ctx.Set<Statistic>().Add(new Statistic { Key = ServerGaugeKeys.RunningJobs(id), Value = 4 });
            await ctx.SaveChangesAsync(Ct);
        }

        var counters = await new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetCounters();

        counters.ShouldNotContain(x => x.Key.StartsWith(ServerGaugeKeys.Prefix, StringComparison.Ordinal));
    }

    [TimedFact]
    public async Task CleanUpServersAsync_DeadServerWithARunningJobGauge_RemovesItsGaugeOnly()
    {
        var dead = Guid.NewGuid();
        var alive = Guid.NewGuid();
        await using (var ctx = _fixture.CreateContext())
        {
            ctx.Set<Server>().AddRange(NewServer(dead, DateTime.UtcNow.AddMinutes(-10)), NewServer(alive, DateTime.UtcNow));
            ctx.Set<Statistic>().AddRange(
                new Statistic { Key = ServerGaugeKeys.RunningJobs(dead), Value = 3 },
                new Statistic { Key = ServerGaugeKeys.RunningJobs(alive), Value = 1 });
            await ctx.SaveChangesAsync(Ct);
        }

        var removed = await TestTasks
            .CreateServerCleanup(_fixture.CreateContext(), TimeProvider.System, TimeSpan.FromMinutes(5))
            .CleanUpServersAsync(Ct);

        removed.ShouldBe(1);
        var keys = await _fixture.CreateContext().Set<Statistic>()
            .Where(x => x.Key.StartsWith(ServerGaugeKeys.Prefix))
            .Select(x => x.Key)
            .ToListAsync(Ct);
        keys.ShouldBe([ServerGaugeKeys.RunningJobs(alive)]);
    }

    private static Server NewServer(Guid id, DateTime lastHeartbeat) =>
        new()
        {
            Id = id,
            StartedTime = lastHeartbeat,
            LastHeartbeatTime = lastHeartbeat,
        };
}
