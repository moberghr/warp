using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Observability;

[GenerateDatabaseTests]
public abstract class StatsTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected StatsTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task GetStatsHistory_ReturnsHourlyData()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var hourKey = $"stats:succeeded:{DateTime.UtcNow:yyyy-MM-dd-HH}";
        ctx.Set<Statistic>().Add(new Statistic { Key = hourKey, Value = 5 });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var history = await svc.GetStatsHistory(24);

        // Assert
        history.Count.ShouldBeGreaterThanOrEqualTo(1);
        history.ShouldContain(p => p.Succeeded >= 5);
    }

    [TimedFact]
    public async Task GetStatsHistory_HugeWindow_ClampedInsteadOfFailing()
    {
        // ?hours=2147483647 reached AddHours(-hours) unclamped and threw (a 500 from the endpoint).
        var ctx = _fixture.CreateContext();
        var hourKey = $"stats:succeeded:{DateTime.UtcNow.AddHours(-1):yyyy-MM-dd-HH}";
        ctx.Set<Statistic>().Add(new Statistic { Key = hourKey, Value = 3 });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var history = await svc.GetStatsHistory(int.MaxValue);

        history.ShouldContain(p => p.Succeeded == 3);
    }

    [TimedFact]
    public async Task GetWarpStatus_ReturnsCorrectCounts()
    {
        // Arrange
        var ctx = _fixture.CreateContext();

        for (var i = 0; i < 3; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Enqueued,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
            });
        }

        for (var i = 0; i < 2; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
            });
        }

        ctx.Set<Job>().Add(new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var status = await svc.GetWarpStatus();

        // Assert
        status.Created.ShouldBe(3);
        status.Failed.ShouldBe(2);
        status.Completed.ShouldBe(1);
        status.Total.ShouldBe(6);
    }

    [TimedFact]
    public async Task GetServers_ReturnsRegisteredServers()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var serverId = Guid.NewGuid();
        var worker1Id = Guid.NewGuid();
        var worker2Id = Guid.NewGuid();

        ctx.Set<Server>().Add(new Server
        {
            Id = serverId,
            StartedTime = DateTime.UtcNow,
            LastHeartbeatTime = DateTime.UtcNow,
            ServiceCount = 2,
        });
        ctx.Set<Warp.Core.Data.Entities.Worker>().Add(new Warp.Core.Data.Entities.Worker
        {
            Id = worker1Id,
            ServerId = serverId,
            StartedTime = DateTime.UtcNow,
            LastHeartbeatTime = DateTime.UtcNow,
        });
        ctx.Set<Warp.Core.Data.Entities.Worker>().Add(new Warp.Core.Data.Entities.Worker
        {
            Id = worker2Id,
            ServerId = serverId,
            StartedTime = DateTime.UtcNow,
            LastHeartbeatTime = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var servers = await svc.GetServers();

        // Assert
        servers.Count.ShouldBe(1);
        servers[0].Id.ShouldBe(serverId);
        servers[0].Workers.Count.ShouldBe(2);
    }

    [TimedFact]
    public async Task GetStatsHistory_MixedTiersAndTables_SumsSucceededAndFailedPerHourInsideTheWindow()
    {
        // Arrange — the clock sits on a whole hour, so the window starts exactly on the 11-29 12:00 bucket.
        var ctx = _fixture.CreateContext();
        ctx.Set<Statistic>().AddRange(
            new Statistic { Key = "stats:succeeded:2026-11-30-10", Value = 4 },
            new Statistic { Key = "stats:failed:h1:2026-11-30-10", Value = 5 },
            new Statistic { Key = "stats:succeeded:m5:2026-11-30-11-05", Value = 1 },
            new Statistic { Key = "stats:succeeded:2026-11-29-12", Value = 7 },
            new Statistic { Key = "stats:succeeded:2026-11-29-11", Value = 100 },
            new Statistic { Key = "stats:requeued:2026-11-30-08", Value = 9 });
        ctx.Set<Counter>().AddRange(
            new Counter { Key = "stats:succeeded:2026-11-30-10", Value = 1 },
            new Counter { Key = "stats:succeeded:2026-11-30-10", Value = 2 },
            new Counter { Key = "stats:failed:2026-11-30-11", Value = 6 },
            new Counter { Key = "stats:requeued:2026-11-30-07", Value = 9 });
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(new DateTimeOffset(Noon)));
        var history = await svc.GetStatsHistory(24);

        // Assert — oldest hour first; other stats families add no point.
        history.Select(x => (x.Hour, x.Succeeded, x.Failed)).ShouldBe(
        [
            (Utc(2026, 11, 29, 12), 7L, 0L),
            (Utc(2026, 11, 30, 10), 7L, 5L),
            (Utc(2026, 11, 30, 11), 1L, 6L),
        ]);
    }

    [TimedFact]
    public async Task GetStatsHistory_DeeperKeyUnderTheSucceededPrefix_CountsAsNeitherOutcome()
    {
        // Arrange — the base key "stats:succeeded:billing" is neither the succeeded nor the failed family.
        var ctx = _fixture.CreateContext();
        ctx.Set<Statistic>().Add(new Statistic { Key = "stats:succeeded:billing:2026-11-30-10", Value = 5 });
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(new DateTimeOffset(Noon)));
        var history = await svc.GetStatsHistory(24);

        // Assert
        history.Select(x => (x.Hour, x.Succeeded, x.Failed)).ShouldBe([(Utc(2026, 11, 30, 10), 0L, 0L)]);
    }

    [TimedFact]
    public async Task GetWarpStatus_EnqueuedDueAndFutureJobs_CountsOnlyDueEnqueuedAsCreated()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(
            NewJob(State.Enqueued, Noon),
            NewJob(State.Enqueued, Noon.AddHours(1)),
            NewJob(State.Completed, Noon.AddHours(1)),
            NewJob(State.Scheduled, Noon.AddHours(1)));
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(new DateTimeOffset(Noon)));
        var status = await svc.GetWarpStatus();

        // Assert — the due-time cut applies to Enqueued only, and is inclusive of now.
        status.Created.ShouldBe(1);
        status.Completed.ShouldBe(1);
        status.Scheduled.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetWarpStatus_DroppedRecordBuckets_SumsOnlyThisPipelinesBucketsFromTheLast24Hours()
    {
        // Arrange — the window starts exactly on the 11-29 12:00 bucket, which is inside it.
        var adapter = DroppedRecordKeys.Base(DropPipeline.Adapter);
        var endpoint = DroppedRecordKeys.Base(DropPipeline.Endpoint);
        var bridge = DroppedRecordKeys.Base(DropPipeline.Bridge);
        var windowStart = Noon.AddHours(-24);
        var ctx = _fixture.CreateContext();
        ctx.Set<Statistic>().AddRange(
            new Statistic { Key = adapter + MetricTiers.Suffix(MetricTier.Hourly, windowStart, 5), Value = 2 },
            new Statistic { Key = adapter + MetricTiers.Suffix(MetricTier.Fine, Noon.AddMinutes(-5), 5), Value = 3 },
            new Statistic { Key = adapter + MetricTiers.Suffix(MetricTier.Hourly, windowStart.AddHours(-1), 5), Value = 100 },
            new Statistic { Key = adapter + ":total", Value = 1_000 },
            new Statistic { Key = adapter + "x" + MetricTiers.Suffix(MetricTier.Hourly, Noon.AddHours(-1), 5), Value = 10_000 });
        ctx.Set<Counter>().AddRange(
            new Counter { Key = endpoint + MetricTiers.Suffix(MetricTier.Hourly, Noon.AddHours(-1), 5), Value = 4 },
            new Counter { Key = endpoint + MetricTiers.Suffix(MetricTier.Hourly, Noon.AddHours(-1), 5), Value = 6 },
            new Counter { Key = endpoint + MetricTiers.Suffix(MetricTier.Hourly, windowStart, 5), Value = 7 },
            new Counter { Key = endpoint + MetricTiers.Suffix(MetricTier.Hourly, windowStart.AddHours(-1), 5), Value = 100 },
            new Counter { Key = endpoint + ":total", Value = 1_000 },
            new Counter { Key = bridge + MetricTiers.Suffix(MetricTier.Fine, Noon.AddMinutes(-10), 5), Value = 8 });
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(new DateTimeOffset(Noon)));
        var status = await svc.GetWarpStatus();

        // Assert
        status.AdapterRecordsDropped.ShouldBe(5);
        status.EndpointRecordsDropped.ShouldBe(17);
        status.ClientRecordsDropped.ShouldBe(0);
        status.BridgeRecordsDropped.ShouldBe(8);
    }

    [TimedFact]
    public async Task GetServerCount_TwoServers_ReturnsTwo()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        ctx.Set<Server>().AddRange(
            new Server { Id = Guid.NewGuid(), StartedTime = Noon, LastHeartbeatTime = Noon },
            new Server { Id = Guid.NewGuid(), StartedTime = Noon, LastHeartbeatTime = Noon });
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(new DateTimeOffset(Noon)));
        var count = await svc.GetServerCount();

        // Assert
        count.ShouldBe(2);
    }

    private static readonly DateTime Noon = Utc(2026, 11, 30, 12);

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private static DateTime Utc(int year, int month, int day, int hour) => new(year, month, day, hour, 0, 0, DateTimeKind.Utc);

    private static Job NewJob(State state, DateTime scheduleTime)
    {
        return new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = state,
            CreateTime = Noon.AddHours(-1),
            ScheduleTime = scheduleTime,
            Queue = "default",
        };
    }
}
