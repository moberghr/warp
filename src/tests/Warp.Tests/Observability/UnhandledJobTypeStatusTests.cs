using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.Observability;

// The job types servers reported at their start that they cannot run (#558), as the dashboard reads them from /status:
// only reports of servers still registered, one entry per type naming every server that cannot run it, and the rows
// removed with a dead server.
[GenerateDatabaseTests]
public abstract class UnhandledJobTypeStatusTestsBase : IAsyncLifetime
{
    private const string Type = "Shop.Orders.SendInvoice";

    private readonly IDatabaseFixture _fixture;

    protected UnhandledJobTypeStatusTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // A rolling deploy that renamed the type: the two new servers report it, the old one (still running it) reports
    // nothing, and a report left by a server that is gone is not read.
    [TimedFact]
    public async Task GetWarpStatus_TwoNewServersReportARenamedTypeBesideAnOldOne_ShowsTheTypeOnceWithTheTwoServers()
    {
        var started = new DateTime(2026, 12, 21, 10, 2, 0, DateTimeKind.Utc);
        var oldServer = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await using (var ctx = _fixture.CreateContext())
        {
            ctx.Set<Server>().AddRange(
                NewServer(oldServer, "web-1", "1.0.0", started.AddDays(-1)),
                NewServer(first, "web-2", "2.0.0", started),
                NewServer(second, "web-3", "2.0.0", started.AddMinutes(1)));
            ctx.Set<Statistic>().AddRange(
                new Statistic { Key = ServerGaugeKeys.UnhandledType(first, UnhandledTypeProblem.TypeNotFound, Type), Value = 120 },
                new Statistic { Key = ServerGaugeKeys.UnhandledType(second, UnhandledTypeProblem.TypeNotFound, Type), Value = ServerGaugeKeys.UnhandledJobs(5_000, atLeast: true) },
                new Statistic { Key = ServerGaugeKeys.UnhandledType(Guid.NewGuid(), UnhandledTypeProblem.NoHandler, "Shop.Orders.Gone"), Value = 3 },
                new Statistic { Key = ServerGaugeKeys.UnhandledType(first, UnhandledTypeProblem.NoHandler, "Shop.Orders.OrderPlaced", JobKind.Message), Value = 1 },
                new Statistic { Key = ServerGaugeKeys.UnhandledType(first, UnhandledTypeProblem.TypeNotFound, "Shop." + new string('A', 600)), Value = 1 },
                new Statistic { Key = ServerGaugeKeys.RunningJobs(first), Value = 2 });
            await ctx.SaveChangesAsync(Ct);
        }

        var status = await new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetWarpStatus();

        status.UnhandledJobTypes.Select(x => (x.Kind, x.NameCut, x.Problem)).ShouldBe(
        [
            ("job", true, "type-not-found"),
            ("message", false, "no-handler"),
            ("job", false, "type-not-found"),
        ]);
        status.UnhandledJobTypes[1].Name.ShouldBe("Shop.Orders.OrderPlaced");
        var type = status.UnhandledJobTypes[2];
        type.Name.ShouldBe(Type);
        type.Problem.ShouldBe("type-not-found");
        type.Servers.Select(x => (x.Server, x.Version, x.CheckedAt, x.Jobs, x.JobsAtLeast)).ShouldBe(
        [
            ("web-2", "2.0.0", started, 120L, false),
            ("web-3", "2.0.0", started.AddMinutes(1), 5_000L, true),
        ]);
        status.RunningJobs.ShouldBe(2);
    }

    [TimedFact]
    public async Task CleanUpServersAsync_DeadServerWithAReport_RemovesItsReportOnly()
    {
        var dead = Guid.NewGuid();
        var alive = Guid.NewGuid();
        var deadKey = ServerGaugeKeys.UnhandledType(dead, UnhandledTypeProblem.TypeNotFound, Type);
        var aliveKey = ServerGaugeKeys.UnhandledType(alive, UnhandledTypeProblem.TypeNotFound, Type);
        await using (var ctx = _fixture.CreateContext())
        {
            ctx.Set<Server>().AddRange(NewServer(dead, "web-1", null, DateTime.UtcNow.AddMinutes(-10)), NewServer(alive, "web-2", null, DateTime.UtcNow));
            ctx.Set<Statistic>().AddRange(new Statistic { Key = deadKey, Value = 3 }, new Statistic { Key = aliveKey, Value = 3 });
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
        keys.ShouldBe([aliveKey]);
    }

    private static Server NewServer(Guid id, string name, string? version, DateTime time) =>
        new()
        {
            Id = id,
            ServerName = name,
            Version = version,
            StartedTime = time,
            LastHeartbeatTime = time,
        };
}
