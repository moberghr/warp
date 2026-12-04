using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.Bridging;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Handlers.Generated;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.Observability;

[GenerateDatabaseTests]
public abstract class HourlyStatsTestsBase : IAsyncLifetime
{
    // Counter increments are summed here rather than written as rows. Tests that assert on
    // Counter/Statistic rows flush it with TestTasks.FlushCountersAsync before reading.
    private readonly WarpCounterBuffer _counterBuffer = new();

    private readonly IDatabaseFixture _fixture;
    private static readonly Guid ServerId = Guid.NewGuid();
    private static readonly Guid WorkerId = Guid.NewGuid();

    protected HourlyStatsTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        await _fixture.ResetAsync();

        await TestWorkerHarness.SeedServerAndWorkerAsync(_fixture, ServerId, WorkerId, Xunit.TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private WarpWorkerService<TestContext> CreateWorker() =>
        TestWorkerHarness.Create(_fixture, _counterBuffer, ServerId, WorkerId).Worker;

    [TimedFact]
    public async Task GetAndProcessJob_FailedJob_IncrementsFailedStatAndItsHourlyBucket()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Enqueued,
            Type = typeof(ThrowExceptionRequest).AssemblyQualifiedName,
            Message = JsonSerializer.Serialize(new ThrowExceptionRequest()),
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var worker = CreateWorker();

        // Act
        await worker.GetAndProcessJob(CancellationToken.None);
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());

        await Warp.Tests.Helpers.TestTasks.CreateCounterAggregator(_fixture.CreateContext()).AggregateCountersAsync(CancellationToken.None);

        // Assert
        var hourKey = $"stats:failed:{DateTime.UtcNow:yyyy-MM-dd-HH}";
        var stat = await _fixture.CreateContext().Set<Statistic>()
            .FindAsync([hourKey], Xunit.TestContext.Current.CancellationToken);

        stat.ShouldNotBeNull();
        stat.Value.ShouldBe(1);

        // The lifetime total moves with its hourly bucket.
        var lifetime = await _fixture.CreateContext().Set<Statistic>()
            .FindAsync(["stats:failed"], Xunit.TestContext.Current.CancellationToken);
        lifetime.ShouldNotBeNull();
        lifetime.Value.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetAndProcessJob_MultipleJobs_SucceededStatAndItsHourlyBucketAccumulate()
    {
        // Arrange — create 3 jobs
        var ctx = _fixture.CreateContext();
        for (var i = 0; i < 3; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Enqueued,
                Type = typeof(UnitRequest).AssemblyQualifiedName,
                Message = JsonSerializer.Serialize(new UnitRequest()),
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var worker = CreateWorker();

        // Act
        await worker.GetAndProcessJob(CancellationToken.None);
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());
        await worker.GetAndProcessJob(CancellationToken.None);
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());
        await worker.GetAndProcessJob(CancellationToken.None);
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());

        await Warp.Tests.Helpers.TestTasks.CreateCounterAggregator(_fixture.CreateContext()).AggregateCountersAsync(CancellationToken.None);

        // Assert
        var hourKey = $"stats:succeeded:{DateTime.UtcNow:yyyy-MM-dd-HH}";
        var stat = await _fixture.CreateContext().Set<Statistic>()
            .FindAsync([hourKey], Xunit.TestContext.Current.CancellationToken);

        stat.ShouldNotBeNull();
        stat.Value.ShouldBe(3);

        // The lifetime total moves with its hourly bucket.
        var lifetime = await _fixture.CreateContext().Set<Statistic>()
            .FindAsync(["stats:succeeded"], Xunit.TestContext.Current.CancellationToken);
        lifetime.ShouldNotBeNull();
        lifetime.Value.ShouldBe(3);
    }

    [TimedFact]
    public async Task GetWarpStatus_IncludesHistoricalTotals()
    {
        // Arrange — insert stats
        var ctx = _fixture.CreateContext();
        ctx.Set<Statistic>().Add(new Statistic { Key = "stats:succeeded", Value = 42 });
        ctx.Set<Statistic>().Add(new Statistic { Key = "stats:failed", Value = 7 });
        ctx.Set<Statistic>().Add(new Statistic { Key = "stats:deleted", Value = 3 });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var status = await svc.GetWarpStatus();

        // Assert
        status.TotalSucceeded.ShouldBe(42);
        status.TotalFailed.ShouldBe(7);
        status.TotalDeleted.ShouldBe(3);
    }

    [TimedFact]
    public async Task GetCounters_MergesStatisticsAndPendingCounters()
    {
        // Arrange — Statistic table has aggregated values, Counter table has pending writes for
        // the same key. The merged view must sum them.
        var ctx = _fixture.CreateContext();
        ctx.Set<Statistic>().Add(new Statistic { Key = "stats:succeeded", Value = 100 });
        ctx.Set<Statistic>().Add(new Statistic { Key = "stats:failed", Value = 5 });
        ctx.Set<Counter>().Add(new Counter { Key = "stats:succeeded", Value = 3 });
        ctx.Set<Counter>().Add(new Counter { Key = "stats:succeeded", Value = 2 });
        ctx.Set<Counter>().Add(new Counter { Key = "stats:requeued", Value = 4 });
        ctx.Set<Counter>().Add(new Counter { Key = "addon:custom-metric", Value = 17 });

        // Hourly-bucket rows (internal accounting for the chart) — must be hidden from the page.
        ctx.Set<Statistic>().Add(new Statistic { Key = "stats:succeeded:2026-05-07-10", Value = 50 });
        ctx.Set<Counter>().Add(new Counter { Key = "stats:failed:2026-05-07-11", Value = 2 });

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var counters = await svc.GetCounters();

        // Assert — merged + sorted alphabetically
        counters.Count.ShouldBe(4);

        var succeeded = counters.Single(x => string.Equals(x.Key, "stats:succeeded", StringComparison.Ordinal));
        succeeded.Value.ShouldBe(105);

        var failed = counters.Single(x => string.Equals(x.Key, "stats:failed", StringComparison.Ordinal));
        failed.Value.ShouldBe(5);

        var requeued = counters.Single(x => string.Equals(x.Key, "stats:requeued", StringComparison.Ordinal));
        requeued.Value.ShouldBe(4);

        // Addons can write arbitrary keys; they show up too.
        var custom = counters.Single(x => string.Equals(x.Key, "addon:custom-metric", StringComparison.Ordinal));
        custom.Value.ShouldBe(17);

        // Sorted by key
        counters.Select(x => x.Key).ShouldBe(["addon:custom-metric", "stats:failed", "stats:requeued", "stats:succeeded"]);
    }

    [TimedFact]
    public async Task GetCountersHistory_ReturnsHourlyPointsForAllPrefixes()
    {
        // Arrange — insert hourly rows for built-ins + an addon-defined key, plus an out-of-window row.
        var ctx = _fixture.CreateContext();
        var now = DateTime.UtcNow;
        var oneHourAgo = now.AddHours(-1).ToString("yyyy-MM-dd-HH");
        var twoHoursAgo = now.AddHours(-2).ToString("yyyy-MM-dd-HH");
        var outOfWindow = now.AddHours(-100).ToString("yyyy-MM-dd-HH");

        ctx.Set<Statistic>().Add(new Statistic { Key = $"stats:succeeded:{twoHoursAgo}", Value = 10 });
        ctx.Set<Statistic>().Add(new Statistic { Key = $"stats:succeeded:{oneHourAgo}", Value = 20 });
        ctx.Set<Statistic>().Add(new Statistic { Key = $"stats:failed:{oneHourAgo}", Value = 3 });
        ctx.Set<Statistic>().Add(new Statistic { Key = $"stats:requeued:{oneHourAgo}", Value = 1 });
        ctx.Set<Statistic>().Add(new Statistic { Key = $"addon:custom-metric:{oneHourAgo}", Value = 7 });

        // Pending Counter row for the same hour as a Statistic row — must merge.
        ctx.Set<Counter>().Add(new Counter { Key = $"stats:succeeded:{oneHourAgo}", Value = 5 });

        // Out-of-window — must be excluded.
        ctx.Set<Statistic>().Add(new Statistic { Key = $"stats:succeeded:{outOfWindow}", Value = 999 });

        // Rolled-up (non-hourly) — must be excluded; the chart endpoint only returns hourly rows.
        ctx.Set<Statistic>().Add(new Statistic { Key = "stats:succeeded", Value = 9999 });

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var history = await svc.GetCountersHistory(24);

        // Assert — out-of-window and rolled-up rows are excluded
        history.Any(p => p.Value == 999).ShouldBeFalse("out-of-window row must not be returned");
        history.Any(p => p.Value == 9999).ShouldBeFalse("rolled-up row must not be returned");

        // Each hourly row surfaces with its base key (no date suffix) and merged value.
        var succeededRecent = history.Single(p => string.Equals(p.Key, "stats:succeeded", StringComparison.Ordinal) && p.Value == 25);
        succeededRecent.ShouldNotBeNull();

        var succeededOlder = history.Single(p => string.Equals(p.Key, "stats:succeeded", StringComparison.Ordinal) && p.Value == 10);
        succeededOlder.ShouldNotBeNull();

        history.Any(p => string.Equals(p.Key, "stats:failed", StringComparison.Ordinal) && p.Value == 3).ShouldBeTrue();
        history.Any(p => string.Equals(p.Key, "stats:requeued", StringComparison.Ordinal) && p.Value == 1).ShouldBeTrue();

        // Addon-defined hourly metrics surface alongside built-ins.
        history.Any(p => string.Equals(p.Key, "addon:custom-metric", StringComparison.Ordinal) && p.Value == 7).ShouldBeTrue();
    }

    [TimedFact]
    public async Task GetCountersHistory_MarkedTiers_ReadsOnlyBucketsInsideTheWindow()
    {
        var ctx = _fixture.CreateContext();
        var now = DateTime.UtcNow;
        var fine = MetricTiers.Suffix(MetricTier.Fine, now.AddMinutes(-30), 5);
        var hourly = MetricTiers.Suffix(MetricTier.Hourly, now.AddHours(-3), 5);
        var dailyOld = MetricTiers.Suffix(MetricTier.Daily, now.AddDays(-20), 5);

        ctx.Set<Statistic>().Add(new Statistic { Key = $"jobstat:type:Acme.Work:hist:succeeded{fine}", Value = 4 });
        ctx.Set<Statistic>().Add(new Statistic { Key = $"jobstat:type:Acme.Work:hist:succeeded{hourly}", Value = 6 });
        ctx.Set<Statistic>().Add(new Statistic { Key = $"jobstat:type:Acme.Work:hist:succeeded{dailyOld}", Value = 999 });
        ctx.Set<Statistic>().Add(new Statistic { Key = $"jobstat:type:Acme.Work:pcth:500{fine}", Value = 888 });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var history = await svc.GetCountersHistory(24);

        history.Where(p => string.Equals(p.Key, "jobstat:type:Acme.Work:hist:succeeded", StringComparison.Ordinal)).Sum(p => p.Value).ShouldBe(10);
        history.Any(p => p.Value is 999 or 888).ShouldBeFalse();
    }

    [TimedFact]
    public async Task GetCountersHistory_HugeWindow_ClampedInsteadOfFailing()
    {
        var ctx = _fixture.CreateContext();
        var lastHour = MetricTiers.Suffix(MetricTier.Hourly, DateTime.UtcNow.AddHours(-1), 5);
        ctx.Set<Statistic>().Add(new Statistic { Key = $"stats:succeeded{lastHour}", Value = 3 });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var history = await svc.GetCountersHistory(int.MaxValue);

        history.ShouldContain(p => string.Equals(p.Key, "stats:succeeded", StringComparison.Ordinal) && p.Value == 3);
    }

    [TimedFact]
    public async Task GetCounters_LifetimeKeyWithTierLikeSegment_StaysInTheTable()
    {
        // A queue, application or adapter can be named "h1": its lifetime counters are not buckets.
        var ctx = _fixture.CreateContext();
        ctx.Set<Statistic>().Add(new Statistic { Key = "qwait:h1:count", Value = 3 });
        ctx.Set<Counter>().Add(new Counter { Key = "adapter:d1:total", Value = 4 });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var counters = await svc.GetCounters();

        counters.Select(x => x.Key).ShouldBe(["adapter:d1:total", "qwait:h1:count"]);
    }

    [TimedFact]
    public async Task GetCounters_MarkedTierBuckets_ExcludedFromTheTable()
    {
        var ctx = _fixture.CreateContext();
        var now = DateTime.UtcNow;
        ctx.Set<Statistic>().Add(new Statistic { Key = "jobstat:type:Acme.Work:succeeded", Value = 12 });
        ctx.Set<Statistic>().Add(new Statistic { Key = $"jobstat:type:Acme.Work:hist:succeeded{MetricTiers.Suffix(MetricTier.Fine, now, 5)}", Value = 1 });
        ctx.Set<Statistic>().Add(new Statistic { Key = $"jobstat:type:Acme.Work:hist:succeeded{MetricTiers.Suffix(MetricTier.Hourly, now, 5)}", Value = 1 });
        ctx.Set<Counter>().Add(new Counter { Key = $"jobstat:type:Acme.Work:hist:succeeded{MetricTiers.Suffix(MetricTier.Daily, now, 5)}", Value = 1 });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var counters = await svc.GetCounters();

        counters.ShouldHaveSingleItem().Key.ShouldBe("jobstat:type:Acme.Work:succeeded");
    }

    [TimedFact]
    public async Task GetCounters_BridgeIdentityAndGaugeRows_ExcludedFromTheTable()
    {
        // The bridge's identity and gauge rows hold timestamps and readings, not counts; the Bridges page shows them.
        var ctx = _fixture.CreateContext();
        ctx.Set<Statistic>().AddRange(
            new Statistic { Key = "stats:succeeded", Value = 3 },
            new Statistic { Key = $"{BridgeListenerStats.IdentityPrefix}sqs:orders", Value = 1_764_669_600_000 },
            new Statistic { Key = $"{BridgeListenerStats.JobTypePrefix}sqs:orders:Acme.Work", Value = 1_764_669_600_000 },
            new Statistic { Key = $"{BridgeListenerStats.SendIdentityPrefix}sqs:orders", Value = 1_764_669_600_000 },
            new Statistic { Key = $"{BridgeListenerStats.GaugePrefix}depth:q1", Value = 17 });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var counters = await svc.GetCounters();

        counters.ShouldHaveSingleItem().Key.ShouldBe("stats:succeeded");
    }

    [TimedFact]
    public async Task GetCountersHistory_BucketsAroundTheWindowStart_ReturnsInWindowHoursOrderedByHourThenKey()
    {
        // Arrange — the clock sits on a whole hour, so the 24h window starts exactly on the 11-29 12:00
        // bucket. The 11-29 11:00 bucket is on a day the SQL pre-filter reads, so only the hour cut drops it.
        var noon = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var ctx = _fixture.CreateContext();
        ctx.Set<Statistic>().AddRange(
            new Statistic { Key = "addon:jobs:2026-11-29-11", Value = 100 },
            new Statistic { Key = "addon:jobs:2026-11-29-12", Value = 7 },
            new Statistic { Key = "addon:jobs:h1:2026-11-30-10", Value = 4 },
            new Statistic { Key = "stats:failed:2026-11-30-10", Value = 2 });
        ctx.Set<Counter>().AddRange(
            new Counter { Key = "addon:jobs:h1:2026-11-30-10", Value = 1 },
            new Counter { Key = "addon:jobs:h1:2026-11-30-10", Value = 2 },
            new Counter { Key = "stats:failed:m5:2026-11-30-11-05", Value = 5 });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(new DateTimeOffset(noon)));
        var history = await svc.GetCountersHistory(24);

        // Assert
        history.Select(x => (x.Hour, x.Key, x.Value)).ShouldBe(
        [
            (noon.AddHours(-24), "addon:jobs", 7L),
            (noon.AddHours(-2), "addon:jobs", 7L),
            (noon.AddHours(-2), "stats:failed", 2L),
            (noon.AddHours(-1), "stats:failed", 5L),
        ]);
    }

    [TimedFact]
    public async Task GetCountersHistory_PcthRowWhoseBaseEndsInPcth_NeverReachesTheChart()
    {
        // Arrange — an unmarked hourly stamp right after ":pcth" leaves a base key that does not contain
        // ":pcth:", so only the SQL LIKE '%:pcth:%' keeps these rows out, in both tables.
        var noon = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var ctx = _fixture.CreateContext();
        ctx.Set<Statistic>().Add(new Statistic { Key = "jobstat:type:Acme.Work:pcth:2026-11-30-10", Value = 888 });
        ctx.Set<Counter>().Add(new Counter { Key = "qwait:queue:default:pcth:2026-11-30-11", Value = 999 });
        ctx.Set<Statistic>().Add(new Statistic { Key = "stats:succeeded:2026-11-30-11", Value = 3 });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(new DateTimeOffset(noon)));
        var history = await svc.GetCountersHistory(24);

        // Assert
        history.Select(x => x.Key).ShouldBe(["stats:succeeded"]);
    }
}
