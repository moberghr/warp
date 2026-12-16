using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.CircuitBreaker;
using Warp.Core.Data.Entities;
using Warp.Core.Endpoints;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Topology;

/// <summary>
/// System topology, the view (§8.35): lanes by the executing application, one external entry per lane, the
/// application filter with its one hop, the badges and the comparison with the previous window. Both providers.
/// </summary>
[GenerateDatabaseTests]
public abstract class TopologyLanesTestsBase : IAsyncLifetime
{
    private const string Invoice = "Shop.SendInvoice, Shop";

    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));

    protected TopologyLanesTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private static TopologyQuery LastHour => new() { Range = "1h" };

    // Published by shop-api, executed mostly by shop-worker (and once by shop-batch): the node sits in shop-worker's
    // lane, and the root job enters through shop-worker's own external node.
    [TimedFact]
    public async Task GetTopology_JobExecutedElsewhere_LaneIsTheExecutingApplication()
    {
        var job = NewJob(Invoice, Now.AddMinutes(-20));
        job.Application = "shop-api";
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(job);
        ctx.Set<Statistic>().AddRange(Executions("shop-worker", Invoice, 3), Executions("shop-batch", Invoice, 1));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var node = result.Nodes.Single(x => string.Equals(x.Id, $"job:{Invoice}", StringComparison.Ordinal));
        node.Application.ShouldBe("shop-worker");
        node.OtherApplications.ShouldBe(["shop-batch"]);
        node.IdentifiedBy.ShouldBe("type");
        result.Edges.Single().Source.ShouldBe("external:shop-worker");
        result.Applications.ShouldBe(["shop-batch", "shop-worker"], ignoreOrder: true);
    }

    // shop-api's lane is its endpoint; one hop keeps the job it starts (shop-worker) but not what that job publishes.
    [TimedFact]
    public async Task GetTopology_ApplicationFilter_KeepsTheLaneAndOneHop()
    {
        var trace = Guid.NewGuid();
        var root = NewJob("Shop.PlaceOrder, Shop", Now.AddMinutes(-10));
        root.TraceId = trace;
        var child = NewJob(Invoice, Now.AddMinutes(-9));
        child.SpawnedByJobId = root.Id;
        var unrelated = NewJob("Shop.Cleanup, Shop", Now.AddMinutes(-8));

        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(root, child, unrelated);
        ctx.Set<EndpointCallLog>().Add(new EndpointCallLog { Method = "POST", RouteTemplate = "api/orders", Operation = "PlaceOrder", Application = "shop-api", Outcome = AdapterCallOutcome.Success, MachineName = "srv", DurationMs = 20, TraceId = trace, Timestamp = Now.AddMinutes(-10) });
        ctx.Set<Statistic>().AddRange(
            Executions("shop-worker", "Shop.PlaceOrder, Shop", 1),
            Executions("shop-worker", Invoice, 1),
            Executions("shop-ops", "Shop.Cleanup, Shop", 1));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour with { Application = "shop-api" }, Ct);

        result.Application.ShouldBe("shop-api");
        result.Nodes.Select(x => x.Id).ShouldBe(["endpoint:POST api/orders", "job:Shop.PlaceOrder, Shop"], ignoreOrder: true);
        result.Edges.Single().Target.ShouldBe("job:Shop.PlaceOrder, Shop");
    }

    [TimedFact]
    public async Task GetTopology_NodeWithSloBreakerIssuesAndBacklog_CarriesBadges()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(NewJob(Invoice, Now.AddMinutes(-5)));
        var breaching = new SloDefinition { Name = "invoices", Kind = SloKind.SuccessRate, Dimension = JobStatsKeys.Sanitize(Invoice), TargetValue = 0.99, WindowSeconds = 3600 };
        var healthy = new SloDefinition { Name = "queue", Kind = SloKind.QueueWaitLatency, Dimension = "default", TargetValue = 1000, Percentile = 95, WindowSeconds = 3600 };
        ctx.Set<SloDefinition>().AddRange(breaching, healthy);
        ctx.Set<CircuitBreakerState>().Add(new CircuitBreakerState { GroupKey = "SendInvoice", State = CircuitState.Open, OpenUntil = Now.AddMinutes(5), FailureCount = 5, LastFailureAt = Now.AddMinutes(-1) });
        ctx.Set<ErrorGroup>().Add(new ErrorGroup
        {
            Fingerprint = "fp-invoice",
            Source = ErrorSource.Job,
            Kind = ErrorKind.Exception,
            ExceptionType = "System.TimeoutException",
            Title = "timeout",
            Culprit = "Shop.SendInvoice",
            FirstSeenAt = Now.AddHours(-2),
            LastSeenAt = Now.AddMinutes(-1),
            Count = 4,
            Status = ErrorGroupStatus.Unresolved,
        });
        ctx.Set<Statistic>().Add(new Statistic { Key = QueueBacklogKeys.Total("default", QueueBacklogKeys.DepthToken), Value = 14 });
        await ctx.SaveChangesAsync(Ct);
        ctx.Set<SloEvaluation>().AddRange(Evaluation(breaching.Id, SloState.Breaching), Evaluation(healthy.Id, SloState.Healthy));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var badges = result.Nodes.Single(x => string.Equals(x.Id, $"job:{Invoice}", StringComparison.Ordinal)).Badges;
        badges.ShouldNotBeNull();
        badges!.Slo.ShouldBe("Breaching");
        badges.CircuitOpen.ShouldBeTrue();
        badges.OpenIssues.ShouldBe(1);
        badges.Backlog.ShouldBe(14);
    }

    // The gauge and the objective name the queue "default"; the node's jobs ran on one or both spellings of it.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetTopology_QueueSpelledInAnotherCase_CountsItsGaugeOnce(bool both)
    {
        var ctx = _fixture.CreateContext();
        var upper = NewJob(Invoice, Now.AddMinutes(-5));
        upper.Queue = "Default";
        ctx.Set<Job>().Add(upper);
        if (both)
        {
            ctx.Set<Job>().Add(NewJob(Invoice, Now.AddMinutes(-4)));
        }

        var objective = new SloDefinition { Name = "queue", Kind = SloKind.QueueWaitLatency, Dimension = "default", TargetValue = 1000, Percentile = 95, WindowSeconds = 3600 };
        ctx.Set<SloDefinition>().Add(objective);
        ctx.Set<Statistic>().Add(new Statistic { Key = QueueBacklogKeys.Total("default", QueueBacklogKeys.DepthToken), Value = 14 });
        await ctx.SaveChangesAsync(Ct);
        ctx.Set<SloEvaluation>().Add(Evaluation(objective.Id, SloState.Breaching));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var matches = both || _fixture.CreateContext().Database.IsSqlServer();
        var badges = result.Nodes.Single(x => string.Equals(x.Id, $"job:{Invoice}", StringComparison.Ordinal)).Badges;
        badges.ShouldNotBeNull();
        badges.Backlog.ShouldBe(matches ? 14 : 0);
        badges.Slo.ShouldBe(matches ? "Breaching" : null);
    }

    // The sampler groups the jobs by the Queue column, where SQL Server takes "default " and "default" for one queue and
    // may hand back either; inside the gauge's key the space makes another key.
    [TimedFact]
    public async Task GetTopology_GaugeStoredWithATrailingSpace_IsTheQueuesWhereTheDatabaseSaysSo()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(NewJob(Invoice, Now.AddMinutes(-5)));
        ctx.Set<Statistic>().Add(new Statistic { Key = QueueBacklogKeys.Total("default ", QueueBacklogKeys.DepthToken), Value = 14 });
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var node = result.Nodes.Single(x => string.Equals(x.Id, $"job:{Invoice}", StringComparison.Ordinal));
        node.Badges.ShouldNotBeNull().Backlog.ShouldBe(_fixture.CreateContext().Database.IsSqlServer() ? 14 : 0);
    }

    // A type-scoped objective names the job type and, optionally, the application that runs it.
    [TimedTheory]
    [InlineData("shop-worker", true)]
    [InlineData("SHOP-WORKER", false)]
    public async Task GetTopology_ObjectiveSpelledInAnotherCase_BadgesTheNodeWhereTheDatabaseSaysSo(string application, bool otherType)
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(NewJob(Invoice, Now.AddMinutes(-5)));
        ctx.Set<Statistic>().Add(Executions("shop-worker", Invoice, 3));
        var type = JobStatsKeys.Sanitize(otherType ? Invoice.ToUpperInvariant() : Invoice);
        var objective = new SloDefinition { Name = "invoices", Kind = SloKind.SuccessRate, Dimension = type, Application = application, TargetValue = 0.99, WindowSeconds = 3600 };
        ctx.Set<SloDefinition>().Add(objective);
        await ctx.SaveChangesAsync(Ct);
        ctx.Set<SloEvaluation>().Add(Evaluation(objective.Id, SloState.Breaching));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var node = result.Nodes.Single(x => string.Equals(x.Id, $"job:{Invoice}", StringComparison.Ordinal));
        node.Application.ShouldBe("shop-worker");
        node.Badges.ShouldNotBeNull().Slo.ShouldBe(_fixture.CreateContext().Database.IsSqlServer() ? "Breaching" : null);
    }

    [TimedFact]
    public async Task GetTopology_ExecutorSpelledInTwoCases_IsOneLaneWhereTheDatabaseSaysSo()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(NewJob(Invoice, Now.AddMinutes(-20)));
        ctx.Set<Statistic>().AddRange(Executions("Shop-Worker", Invoice, 3), Executions("shop-batch", Invoice.ToUpperInvariant(), 1));
        var failed = Executions("shop-worker", Invoice, 1);
        ctx.Set<Counter>().Add(new Counter { Key = failed.Key.Replace($":{JobStatsKeys.SucceededToken}:", $":{JobStatsKeys.FailedToken}:", StringComparison.Ordinal), Value = 1 });
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour with { Application = "shop-worker" }, Ct);

        if (!_fixture.CreateContext().Database.IsSqlServer())
        {
            result.Nodes.ShouldBeEmpty();

            return;
        }

        var node = result.Nodes.Single(x => string.Equals(x.Id, $"job:{Invoice}", StringComparison.Ordinal));
        node.Application.ShouldBe("Shop-Worker");
        node.OtherApplications.ShouldBe(["shop-batch"]);
    }

    [TimedFact]
    public async Task GetTopology_ComparePrevious_ReturnsThePreviousWindowKeyedLikeTheGraph()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(
            NewJob(Invoice, Now.AddMinutes(-90)),
            NewJob(Invoice, Now.AddMinutes(-80), State.Failed),
            NewJob(Invoice, Now.AddMinutes(-10)));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour with { Compare = "previous" }, Ct);

        result.Compare.ShouldNotBeNull();
        result.Compare!.From.ShouldBe(Now.AddHours(-2));
        result.Compare.To.ShouldBe(Now.AddHours(-1));
        var previous = result.Compare.Nodes[$"job:{Invoice}"];
        previous.Count.ShouldBe(2);
        previous.ErrorRate.ShouldBe(0.5);
        result.Compare.Edges.ShouldContainKey($"external->job:{Invoice}:external");
        result.Nodes.Single(x => string.Equals(x.Id, $"job:{Invoice}", StringComparison.Ordinal)).Count.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetTopology_ComparePreviousPastRetention_Throws()
    {
        await Should.ThrowAsync<TopologyQueryValidationException>(() => Service().GetTopology(new TopologyQuery { Range = "24h", Compare = "previous" }, Ct));
    }

    // The job types and the applications of the rows themselves are spelled in two cases: one node, and its lane is
    // chosen from the executions of both spellings together.
    [TimedFact]
    public async Task GetTopology_JobTypeSpelledInTwoCases_IsOneNodeWhereTheDatabaseSaysSo()
    {
        var ctx = _fixture.CreateContext();
        var parent = NewJob(Invoice.ToUpperInvariant(), Now.AddMinutes(-20));
        var child = NewJob("Shop.Ship, Shop", Now.AddMinutes(-10));
        child.SpawnedByJobId = parent.Id = Guid.NewGuid();
        ctx.Set<Job>().AddRange(NewJob(Invoice, Now.AddMinutes(-5)), parent, child);
        ctx.Set<Statistic>().AddRange(Executions("shop-worker", Invoice, 3), Executions("shop-batch", Invoice.ToUpperInvariant(), 5));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var nodes = result.Nodes.Where(x => string.Equals(x.Id, $"job:{Invoice}", StringComparison.OrdinalIgnoreCase)).ToList();
        if (!_fixture.CreateContext().Database.IsSqlServer())
        {
            nodes.Select(x => x.Application).ShouldBe(["shop-worker", "shop-batch"], ignoreOrder: true);

            return;
        }

        var node = nodes.ShouldHaveSingleItem();
        node.Count.ShouldBe(2);
        node.Application.ShouldBe("shop-batch");
        node.OtherApplications.ShouldBe(["shop-worker"]);
        result.Edges.Single(x => string.Equals(x.Target, "job:Shop.Ship, Shop", StringComparison.Ordinal)).Source.ShouldBe(node.Id);
    }

    private static Job NewJob(string type, DateTime createTime, State state = State.Completed) => new()
    {
        Kind = JobKind.Job,
        Type = type,
        CurrentState = state,
        CreateTime = createTime,
        ScheduleTime = createTime,
        Queue = "default",
    };

    private static Statistic Executions(string application, string type, long count) => new()
    {
        Key = JobStatsKeys.AppHistory(application, JobStatsKeys.TypeMarker, JobStatsKeys.Sanitize(type), JobStatsKeys.SucceededToken, MetricTiers.Suffix(MetricTier.Fine, Now.AddMinutes(-30), 5)),
        Value = count,
    };

    private static SloEvaluation Evaluation(int definitionId, SloState state) => new()
    {
        SloDefinitionId = definitionId,
        State = state,
        Attainment = 0.9,
        BudgetRemaining = 0,
        LastEvaluatedAt = Now.AddMinutes(-1),
    };

    private TopologyQueryService<TestContext> Service() => new(
        _fixture.CreateContext(),
        _time,
        new WarpConfiguration(),
        new TopologyCache(_time),
        TopologyQueryService<TestContext>.DefaultMaxJobRows,
        TopologyQueryService<TestContext>.DefaultMaxAdapterRows);
}
