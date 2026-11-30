using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Topology;

/// <summary>
/// System topology (§8.35): <see cref="TopologyQueryService{TContext}.GetTopology"/> aggregates the links the trace
/// view follows per trace into one graph over a window. One test per edge kind, plus the row cap, the retention
/// clamp, an empty window and the cache. Both providers.
/// </summary>
[GenerateDatabaseTests]
public abstract class TopologyQueryTestsBase : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));

    protected TopologyQueryTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private static TopologyQuery LastHour => new() { Range = "1h" };

    [TimedFact]
    public async Task GetTopology_JobPublishedByJob_EdgeFromPublisherWithTargetTiming()
    {
        var publisher = NewJob("Shop.PlaceOrder, Shop", Now.AddMinutes(-30));
        var child = NewJob("Shop.SendInvoice, Shop", Now.AddMinutes(-29));
        child.SpawnedByJobId = publisher.Id;

        // Scheduled at -29m, started at +2s (queue wait 2,000 ms), ran 500 ms.
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(publisher, child);
        ctx.Set<JobLog>().Add(Terminal(child.Id, Now.AddMinutes(-29).AddMilliseconds(2_500), 500));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var edge = result.Edges.Single(x => string.Equals(x.Target, "job:Shop.SendInvoice, Shop", StringComparison.Ordinal));
        edge.Source.ShouldBe("job:Shop.PlaceOrder, Shop");
        edge.Kind.ShouldBe(TopologyEdgeKinds.Published);
        edge.Count.ShouldBe(1);
        edge.Exact.ShouldBeTrue();
        edge.P50Ms.ShouldBe(500);
        edge.QueueWaitP50Ms.ShouldNotBeNull();
        edge.QueueWaitP50Ms!.Value.ShouldBe(2_000, 1);

        var node = result.Nodes.Single(x => string.Equals(x.Id, "job:Shop.SendInvoice, Shop", StringComparison.Ordinal));
        node.Name.ShouldBe("SendInvoice");
        node.ErrorRate.ShouldBe(0);
    }

    [TimedFact]
    public async Task GetTopology_MessageRoutedToHandlers_OneEdgePerHandlerWithErrors()
    {
        var message = NewJob("Shop.OrderPlaced, Shop", Now.AddMinutes(-20), kind: JobKind.Message);
        var billing = NewJob("Shop.OrderPlaced, Shop", Now.AddMinutes(-19), state: State.Failed);
        billing.ParentJobId = message.Id;
        billing.HandlerType = "Shop.BillingHandler, Shop";
        var email = NewJob("Shop.OrderPlaced, Shop", Now.AddMinutes(-19));
        email.ParentJobId = message.Id;
        email.HandlerType = "Shop.EmailHandler, Shop";

        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(message, billing, email);
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var routed = result.Edges
            .Where(x => string.Equals(x.Kind, TopologyEdgeKinds.Routed, StringComparison.Ordinal))
            .ToList();
        routed.Count.ShouldBe(2);
        routed.ShouldAllBe(x => string.Equals(x.Source, "message:Shop.OrderPlaced, Shop", StringComparison.Ordinal));
        var failed = routed.Single(x => string.Equals(x.Target, "job:Shop.BillingHandler, Shop", StringComparison.Ordinal));
        failed.Errors.ShouldBe(1);
        failed.ErrorRate.ShouldBe(1);
        routed.Single(x => string.Equals(x.Target, "job:Shop.EmailHandler, Shop", StringComparison.Ordinal)).Errors.ShouldBe(0);
    }

    [TimedFact]
    public async Task GetTopology_BatchPublishedByJob_PublisherToBatchAndBatchToChildren()
    {
        var publisher = NewJob("Shop.Import, Shop", Now.AddMinutes(-10));
        var batch = NewJob("Shop.ImportBatch, Shop", Now.AddMinutes(-9), kind: JobKind.Batch);
        batch.SpawnedByJobId = publisher.Id;
        var row = NewJob("Shop.ImportRow, Shop", Now.AddMinutes(-9));
        row.ParentJobId = batch.Id;
        row.SpawnedByJobId = publisher.Id;

        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(publisher, batch, row);
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        result.Edges.Single(x => string.Equals(x.Target, "batch:Shop.ImportBatch, Shop", StringComparison.Ordinal)).Source.ShouldBe("job:Shop.Import, Shop");
        var batchEdge = result.Edges.Single(x => string.Equals(x.Target, "job:Shop.ImportRow, Shop", StringComparison.Ordinal));
        batchEdge.Source.ShouldBe("batch:Shop.ImportBatch, Shop");
        batchEdge.Kind.ShouldBe(TopologyEdgeKinds.Batch);
    }

    [TimedFact]
    public async Task GetTopology_ContinuationOfJob_ContinuationEdge()
    {
        var parent = NewJob("Shop.Charge, Shop", Now.AddMinutes(-10));
        var continuation = NewJob("Shop.Ship, Shop", Now.AddMinutes(-9));
        continuation.ParentJobId = parent.Id;

        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(parent, continuation);
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var edge = result.Edges.Single(x => string.Equals(x.Target, "job:Shop.Ship, Shop", StringComparison.Ordinal));
        edge.Source.ShouldBe("job:Shop.Charge, Shop");
        edge.Kind.ShouldBe(TopologyEdgeKinds.Continuation);
    }

    [TimedFact]
    public async Task GetTopology_RecurringFiring_EdgeFromRecurringName()
    {
        var definition = new RecurringJob { Name = "nightly-report", Cron = "0 0 * * *", Type = "Shop.Report, Shop", CreatedAt = Now.AddDays(-3) };
        var ctx = _fixture.CreateContext();
        ctx.Set<RecurringJob>().Add(definition);
        await ctx.SaveChangesAsync(Ct);

        var fired = NewJob("Shop.Report, Shop", Now.AddMinutes(-5), state: State.Failed);
        fired.TraceId = fired.Id;
        ctx.Set<Job>().Add(fired);
        ctx.Set<RecurringJobLog>().Add(new RecurringJobLog { RecurringJobId = definition.Id, JobId = fired.Id, CreatedAt = Now.AddMinutes(-5) });
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var edge = result.Edges.Single();
        edge.Source.ShouldBe("recurring:nightly-report");
        edge.Kind.ShouldBe(TopologyEdgeKinds.Recurring);
        var recurring = result.Nodes.Single(x => string.Equals(x.Id, "recurring:nightly-report", StringComparison.Ordinal));
        recurring.Count.ShouldBe(1);
        recurring.Errors.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetTopology_RootJobOfEndpointTrace_EdgeFromEndpoint()
    {
        var trace = Guid.NewGuid();
        var job = NewJob("Shop.PlaceOrder, Shop", Now.AddMinutes(-15));
        job.TraceId = trace;

        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(job);
        ctx.Set<EndpointCallLog>().Add(new EndpointCallLog
        {
            Method = "POST",
            RouteTemplate = "api/orders",
            Operation = "PlaceOrder",
            Application = "shop-api",
            Outcome = AdapterCallOutcome.Success,
            StatusCode = 202,
            MachineName = "srv",
            DurationMs = 40,
            TraceId = trace,
            Timestamp = Now.AddMinutes(-15).AddMilliseconds(-50),
        });
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var edge = result.Edges.Single();
        edge.Source.ShouldBe("endpoint:POST api/orders");
        edge.Kind.ShouldBe(TopologyEdgeKinds.Endpoint);
        var endpoint = result.Nodes.Single(x => string.Equals(x.Id, "endpoint:POST api/orders", StringComparison.Ordinal));
        endpoint.Count.ShouldBe(1);
        endpoint.P50Ms.ShouldBe(40);
        endpoint.Application.ShouldBe("shop-api");
    }

    [TimedFact]
    public async Task GetTopology_RootJobWithNoSource_EdgeFromExternal()
    {
        var job = NewJob("Shop.Cleanup, Shop", Now.AddMinutes(-5));
        job.TraceId = Guid.NewGuid();
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(job);
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var edge = result.Edges.Single();
        edge.Source.ShouldBe(TopologyNodeKinds.External);
        edge.Kind.ShouldBe(TopologyEdgeKinds.External);
        result.Nodes.Single(x => string.Equals(x.Id, TopologyNodeKinds.External, StringComparison.Ordinal)).Count.ShouldBe(1);
    }

    // The publisher is a handler routed from a message, both created before the window: the publisher is named by
    // its handler type, which needs its own parent's kind (read by primary key, not from the window).
    [TimedFact]
    public async Task GetTopology_PublisherBeforeWindow_StillLinkedAndNamedByHandler()
    {
        var message = NewJob("Shop.OrderPlaced, Shop", Now.AddHours(-3), kind: JobKind.Message);
        var handler = NewJob("Shop.OrderPlaced, Shop", Now.AddHours(-3));
        handler.ParentJobId = message.Id;
        handler.HandlerType = "Shop.FulfilmentHandler, Shop";
        var child = NewJob("Shop.Ship, Shop", Now.AddMinutes(-5));
        child.SpawnedByJobId = handler.Id;

        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(message, handler, child);
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var edge = result.Edges.Single();
        edge.Source.ShouldBe("job:Shop.FulfilmentHandler, Shop");
        edge.Target.ShouldBe("job:Shop.Ship, Shop");
        result.Nodes.Single(x => string.Equals(x.Id, "job:Shop.FulfilmentHandler, Shop", StringComparison.Ordinal)).Count.ShouldBe(0);
    }

    // A deploy mid-window bumps the assembly version stored in Job.Type: still one node, named without the version.
    [TimedFact]
    public async Task GetTopology_SameTypeTwoAssemblyVersions_OneNode()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(
            NewJob("Shop.Send, Shop, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", Now.AddMinutes(-30)),
            NewJob("Shop.Send, Shop, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null", Now.AddMinutes(-10)));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var node = result.Nodes.Single(x => string.Equals(x.Kind, TopologyNodeKinds.Job, StringComparison.Ordinal));
        node.Id.ShouldBe("job:Shop.Send, Shop");
        node.Count.ShouldBe(2);
    }

    [TimedFact]
    public async Task GetTopology_MoreJobsThanRowCap_KeepsNewestAndReportsCoveredFrom()
    {
        var ctx = _fixture.CreateContext();
        for (var i = 1; i <= 5; i++)
        {
            ctx.Set<Job>().Add(NewJob("Shop.Tick, Shop", Now.AddMinutes(-i), state: i % 2 == 0 ? State.Failed : State.Completed));
        }

        await ctx.SaveChangesAsync(Ct);

        var result = await Service(maxJobRows: 3).GetTopology(LastHour, Ct);

        result.Truncated.ShouldBeTrue();
        result.MaxJobRows.ShouldBe(3);
        result.CoveredFrom.ShouldBe(Now.AddMinutes(-3), TimeSpan.FromMilliseconds(5));
        result.Nodes.Single(x => string.Equals(x.Id, "job:Shop.Tick, Shop", StringComparison.Ordinal)).Count.ShouldBe(3);
    }

    [TimedFact]
    public async Task GetTopology_WindowPastRetention_ClampedToRetention()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(NewJob("Shop.Old, Shop", Now.AddHours(-3)), NewJob("Shop.New, Shop", Now.AddHours(-1)));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service(retention: TimeSpan.FromHours(2)).GetTopology(new TopologyQuery { Range = "6h" }, Ct);

        result.RetentionClamped.ShouldBeTrue();
        result.From.ShouldBe(Now.AddHours(-2));
        result.RetentionSeconds.ShouldBe(7_200);
        result.Nodes.Select(x => x.Id).ShouldBe(["external", "job:Shop.New, Shop"], ignoreOrder: true);
    }

    [TimedFact]
    public async Task GetTopology_WindowEntirelyBeforeRetention_Throws()
    {
        var query = new TopologyQuery { From = Now.AddDays(-3), To = Now.AddDays(-2) };

        await Should.ThrowAsync<TopologyQueryValidationException>(() => Service().GetTopology(query, Ct));
    }

    [TimedFact]
    public async Task GetTopology_EmptyWindow_ReturnsEmptyGraph()
    {
        var result = await Service().GetTopology(LastHour, Ct);

        result.Nodes.ShouldBeEmpty();
        result.Edges.ShouldBeEmpty();
        result.Truncated.ShouldBeFalse();
        result.CoveredFrom.ShouldBe(result.From);
    }

    [TimedFact]
    public async Task GetTopology_RepeatedWithinTtl_ServedFromCacheThenRefreshed()
    {
        var cache = new TopologyCache(_time);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(NewJob("Shop.Tick, Shop", Now.AddMinutes(-5)));
        await ctx.SaveChangesAsync(Ct);
        (await Service(cache: cache).GetTopology(LastHour, Ct)).Nodes.Count.ShouldBe(2);

        ctx.Set<Job>().Add(NewJob("Shop.Tock, Shop", Now.AddMinutes(-4)));
        await ctx.SaveChangesAsync(Ct);
        _time.Advance(TimeSpan.FromSeconds(10));
        var cached = await Service(cache: cache).GetTopology(new TopologyQuery { From = Now.AddHours(-1), To = Now }, Ct);
        var relative = await Service(cache: cache).GetTopology(LastHour, Ct);

        relative.Nodes.Count.ShouldBe(2);
        cached.Nodes.Count.ShouldBe(2);

        _time.Advance(TimeSpan.FromSeconds(31));
        (await Service(cache: cache).GetTopology(new TopologyQuery { From = Now.AddHours(-1), To = Now }, Ct)).Nodes.Count.ShouldBe(3);
    }

    private static Job NewJob(string type, DateTime createTime, JobKind kind = JobKind.Job, State state = State.Completed) => new()
    {
        Kind = kind,
        Type = type,
        CurrentState = state,
        CreateTime = createTime,
        ScheduleTime = createTime,
        Queue = "default",
    };

    private static JobLog Terminal(Guid jobId, DateTime timestamp, double durationMs) => new()
    {
        JobId = jobId,
        EventType = "Completed",
        Timestamp = timestamp,
        Level = "Information",
        Message = "done",
        DurationMs = durationMs,
    };

    private TopologyQueryService<TestContext> Service(int maxJobRows = TopologyQueryService<TestContext>.DefaultMaxJobRows, int maxAdapterRows = TopologyQueryService<TestContext>.DefaultMaxAdapterRows, TimeSpan? retention = null, TopologyCache? cache = null) => new(
        _fixture.CreateContext(),
        _time,
        new WarpConfiguration { JobExpirationTimeout = retention ?? TimeSpan.FromDays(1) },
        cache ?? new TopologyCache(_time),
        maxJobRows,
        maxAdapterRows);
}
