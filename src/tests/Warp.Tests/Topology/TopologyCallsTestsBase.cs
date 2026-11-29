using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.Adapters;
using Warp.Core.Data.Entities;
using Warp.Core.Endpoints;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Core.Webhooks;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Topology;

/// <summary>
/// System topology, the outside world (§8.35): outbound calls attributed by trace + time overlap, sampled and
/// trimmed call logs against their counters, counter-backed endpoint nodes and the collapsed webhook node. Both
/// providers.
/// </summary>
[GenerateDatabaseTests]
public abstract class TopologyCallsTestsBase : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    private static readonly string Hour11 = AdapterCounterKeys.HourBucket(Now.AddHours(-1));

    private readonly IDatabaseFixture _fixture;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));

    protected TopologyCallsTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private static TopologyQuery LastHour => new() { Range = "1h" };

    [TimedFact]
    public async Task GetTopology_CallInsideJobExecution_ApproximateEdgeFromJob()
    {
        var trace = Guid.NewGuid();
        var job = NewJob("Shop.Charge, Shop", Now.AddMinutes(-30), trace);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(job);
        ctx.Set<JobLog>().Add(Terminal(job.Id, Now.AddMinutes(-30).AddSeconds(2), 1_000));
        ctx.Set<AdapterDefinition>().Add(Definition("payments"));
        ctx.Set<AdapterCallLog>().Add(Call("payments", "Charge", trace, Now.AddMinutes(-30).AddMilliseconds(1_500)));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var edge = result.Edges.Single(x => string.Equals(x.Target, "adapter:payments.Charge", StringComparison.Ordinal));
        edge.Source.ShouldBe("job:Shop.Charge, Shop");
        edge.Kind.ShouldBe(TopologyEdgeKinds.Call);
        edge.Exact.ShouldBeFalse();
        edge.Estimated.ShouldBeFalse();
        edge.Count.ShouldBe(1);
    }

    // Parent runs 0–2 s, the child it published 0.5–1.5 s: a call at 1 s belongs to the child (innermost).
    [TimedFact]
    public async Task GetTopology_CallInsideNestedExecutions_AttributedToInnermost()
    {
        var trace = Guid.NewGuid();
        var start = Now.AddMinutes(-20);
        var parent = NewJob("Shop.PlaceOrder, Shop", start, trace);
        var child = NewJob("Shop.Charge, Shop", start, trace);
        child.SpawnedByJobId = parent.Id;
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(parent, child);
        ctx.Set<JobLog>().AddRange(Terminal(parent.Id, start.AddSeconds(2), 2_000), Terminal(child.Id, start.AddMilliseconds(1_500), 1_000));
        ctx.Set<AdapterDefinition>().Add(Definition("payments"));
        ctx.Set<AdapterCallLog>().Add(Call("payments", "Charge", trace, start.AddSeconds(1)));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        result.Edges.Single(x => string.Equals(x.Target, "adapter:payments.Charge", StringComparison.Ordinal)).Source.ShouldBe("job:Shop.Charge, Shop");
    }

    [TimedFact]
    public async Task GetTopology_CallOutsideAnyJob_AttributedToTheTracesEndpoint()
    {
        var trace = Guid.NewGuid();
        var ctx = _fixture.CreateContext();
        ctx.Set<EndpointCallLog>().Add(Request(trace, Now.AddMinutes(-10)));
        ctx.Set<AdapterDefinition>().Add(Definition("payments"));
        ctx.Set<AdapterCallLog>().Add(Call("payments", "Authorize", trace, Now.AddMinutes(-10).AddMilliseconds(5)));
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var edge = result.Edges.Single();
        edge.Source.ShouldBe("endpoint:POST api/orders");
        edge.Target.ShouldBe("adapter:payments.Authorize");
    }

    // Counters saw 10 successes in the hour, the rows kept 2 (plus a failure, never sampled): ×5 on successes.
    [TimedFact]
    public async Task GetTopology_SampledAdapterRows_CountScaledFromCounters()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<AdapterDefinition>().Add(Definition("payments"));
        ctx.Set<AdapterCallLog>().AddRange(
            Call("payments", "Charge", null, Now.AddMinutes(-40)),
            Call("payments", "Charge", null, Now.AddMinutes(-30)),
            Call("payments", "Charge", null, Now.AddMinutes(-20), AdapterCallOutcome.Failed));
        ctx.Set<Statistic>().AddRange(
            new Statistic { Key = AdapterCounterKeys.History("payments", "success", Hour11), Value = 10 },
            new Statistic { Key = AdapterCounterKeys.History("payments", "failed", Hour11), Value = 1 });
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var node = result.Nodes.Single(x => string.Equals(x.Id, "adapter:payments.Charge", StringComparison.Ordinal));
        node.Count.ShouldBe(11);
        node.Errors.ShouldBe(1);
        node.Estimated.ShouldBeTrue();
        var edge = result.Edges.Single();
        edge.Source.ShouldBe(TopologyNodeKinds.External);
        edge.Count.ShouldBe(11);
        edge.Estimated.ShouldBeTrue();
    }

    [TimedFact]
    public async Task GetTopology_OnlyFailureRowsKept_FlagsSuccessesNotRecorded()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<AdapterDefinition>().Add(Definition("payments"));
        ctx.Set<AdapterCallLog>().Add(Call("payments", "Charge", null, Now.AddMinutes(-20), AdapterCallOutcome.Failed));
        ctx.Set<Statistic>().Add(new Statistic { Key = AdapterCounterKeys.History("payments", "success", Hour11), Value = 5 });
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var node = result.Nodes.Single(x => string.Equals(x.Id, "adapter:payments.Charge", StringComparison.Ordinal));
        node.SuccessesNotRecorded.ShouldBeTrue();
        node.Estimated.ShouldBeFalse();
    }

    // The counters saw calls at 07:00 but the oldest retained row is from 10:30: the count cap trimmed the rest.
    [TimedFact]
    public async Task GetTopology_CallRowsTrimmedInsideWindow_FlagsLowerBound()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<AdapterDefinition>().Add(Definition("payments"));
        ctx.Set<AdapterCallLog>().Add(Call("payments", "Charge", null, Now.AddMinutes(-90)));
        ctx.Set<Statistic>().AddRange(
            new Statistic { Key = AdapterCounterKeys.History("payments", "success", AdapterCounterKeys.HourBucket(Now.AddHours(-5))), Value = 40 },
            new Statistic { Key = AdapterCounterKeys.History("payments", "success", AdapterCounterKeys.HourBucket(Now.AddMinutes(-90))), Value = 1 });
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(new TopologyQuery { Range = "6h" }, Ct);

        result.Nodes.Single(x => string.Equals(x.Id, "adapter:payments.Charge", StringComparison.Ordinal)).LowerBound.ShouldBeTrue();
        result.Edges.Single().LowerBound.ShouldBeTrue();
    }

    // Only the newest calls are loaded; their count is not extrapolated, it is marked as a lower bound.
    [TimedFact]
    public async Task GetTopology_MoreCallsThanRowCap_KeepsNewestAndFlagsLowerBound()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<AdapterDefinition>().Add(Definition("payments"));
        ctx.Set<AdapterCallLog>().AddRange(
            Call("payments", "Charge", null, Now.AddMinutes(-3)),
            Call("payments", "Charge", null, Now.AddMinutes(-2)),
            Call("payments", "Charge", null, Now.AddMinutes(-1)));
        ctx.Set<Statistic>().Add(new Statistic { Key = AdapterCounterKeys.History("payments", "success", Hour11), Value = 3 });
        await ctx.SaveChangesAsync(Ct);

        var result = await Service(maxAdapterRows: 2).GetTopology(LastHour, Ct);

        result.AdapterRowsTruncated.ShouldBeTrue();
        var edge = result.Edges.Single();
        edge.Count.ShouldBe(2);
        edge.LowerBound.ShouldBeTrue();
    }

    // The endpoint node counts every request (the counters); only one request row was kept, so the edge to the
    // job it started is a lower bound (requests whose rows were sampled out left their jobs on external).
    [TimedFact]
    public async Task GetTopology_EndpointWithSampledRows_CountersOnNodeLowerBoundOnEdge()
    {
        var trace = Guid.NewGuid();
        var route = EndpointCounterKeys.NormalizeRoute("POST", "api/orders");
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(NewJob("Shop.PlaceOrder, Shop", Now.AddMinutes(-10), trace));
        ctx.Set<EndpointCallLog>().Add(Request(trace, Now.AddMinutes(-10).AddMilliseconds(-20)));
        ctx.Set<Statistic>().AddRange(
            new Statistic { Key = EndpointCounterKeys.History(route, "success", Hour11), Value = 7 },
            new Statistic { Key = EndpointCounterKeys.History(route, "failed", Hour11), Value = 1 },
            new Statistic { Key = EndpointCounterKeys.History(EndpointCounterKeys.NormalizeRoute("GET", "api/health"), "success", Hour11), Value = 50 });
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var endpoint = result.Nodes.Single(x => string.Equals(x.Id, "endpoint:POST api/orders", StringComparison.Ordinal));
        endpoint.Count.ShouldBe(8);
        endpoint.Errors.ShouldBe(1);
        endpoint.StatsSource.ShouldBe(TopologyStatsSources.Counters);
        result.Nodes.Single(x => string.Equals(x.Id, "endpoint:GET api/health", StringComparison.Ordinal)).Count.ShouldBe(50);
        var edge = result.Edges.Single();
        edge.Source.ShouldBe("endpoint:POST api/orders");
        edge.LowerBound.ShouldBeTrue();
    }

    // A send from a job runs one executor per attempt; the executor is not drawn: sender → webhook node, counted in
    // deliveries with the attempts beside it. The retry was staged by a server task (no publisher) and still
    // belongs to the sender of the delivery's first run.
    [TimedFact]
    public async Task GetTopology_WebhookSentByJob_CollapsesExecutorIntoWebhookNode()
    {
        var delivery = new WebhookDelivery
        {
            EventType = "order.created",
            EventId = "evt-1",
            Url = "https://example.com/hook",
            PayloadJson = "{}",
            Status = WebhookDeliveryStatus.Delivered,
            AttemptCount = 2,
            CreatedAt = Now.AddMinutes(-30),
        };
        var sender = NewJob("Shop.PlaceOrder, Shop", Now.AddMinutes(-30), Guid.NewGuid());
        var first = Executor(delivery.Id, Now.AddMinutes(-30).AddSeconds(1));
        first.SpawnedByJobId = sender.Id;
        first.TraceId = sender.TraceId;
        var retry = Executor(delivery.Id, Now.AddMinutes(-29));
        retry.TraceId = retry.Id;

        var ctx = _fixture.CreateContext();
        ctx.Set<WebhookDelivery>().Add(delivery);
        ctx.Set<Job>().AddRange(sender, first, retry);
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        result.Nodes.ShouldNotContain(x => x.FullName.Contains(nameof(ExecuteWebhookDelivery), StringComparison.Ordinal));
        var webhook = result.Nodes.Single(x => string.Equals(x.Id, "webhook:order.created", StringComparison.Ordinal));
        webhook.Count.ShouldBe(1);
        webhook.Attempts.ShouldBe(2);
        webhook.Statuses.ShouldNotBeNull();
        webhook.Statuses!["Delivered"].ShouldBe(1);
        var edge = result.Edges.Single(x => string.Equals(x.Target, "webhook:order.created", StringComparison.Ordinal));
        edge.Source.ShouldBe("job:Shop.PlaceOrder, Shop");
        edge.Kind.ShouldBe(TopologyEdgeKinds.Webhook);
        edge.Count.ShouldBe(1);
        edge.Attempts.ShouldBe(2);
    }

    [TimedFact]
    public async Task GetTopology_ExhaustedDeliveryInWindow_CountsAsWebhookError()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<WebhookDelivery>().AddRange(
            new WebhookDelivery { EventType = "order.created", EventId = "a", Url = "https://example.com/a", PayloadJson = "{}", Status = WebhookDeliveryStatus.Exhausted, CreatedAt = Now.AddMinutes(-20) },
            new WebhookDelivery { EventType = "order.created", EventId = "b", Url = "https://example.com/b", PayloadJson = "{}", Status = WebhookDeliveryStatus.Delivered, CreatedAt = Now.AddMinutes(-10) });
        await ctx.SaveChangesAsync(Ct);

        var result = await Service().GetTopology(LastHour, Ct);

        var webhook = result.Nodes.Single();
        webhook.Id.ShouldBe("webhook:order.created");
        webhook.Count.ShouldBe(2);
        webhook.Errors.ShouldBe(1);
        webhook.ErrorRate.ShouldBe(0.5);
    }

    private static Job NewJob(string type, DateTime createTime, Guid? trace) => new()
    {
        Kind = JobKind.Job,
        Type = type,
        CurrentState = State.Completed,
        CreateTime = createTime,
        ScheduleTime = createTime,
        Queue = "default",
        TraceId = trace,
    };

    private static Job Executor(Guid deliveryId, DateTime createTime) => new()
    {
        Kind = JobKind.Job,
        Type = typeof(ExecuteWebhookDelivery).AssemblyQualifiedName,
        Message = JsonSerializer.Serialize(new ExecuteWebhookDelivery { DeliveryId = deliveryId }),
        CurrentState = State.Completed,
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

    private static AdapterDefinition Definition(string name) => new() { Name = name, FirstSeenAt = Now.AddDays(-1), LastSeenAt = Now };

    private static AdapterCallLog Call(string adapter, string operation, Guid? trace, DateTime timestamp, AdapterCallOutcome outcome = AdapterCallOutcome.Success) => new()
    {
        AdapterName = adapter,
        Operation = operation,
        Outcome = outcome,
        MachineName = "srv",
        DurationMs = 15,
        TraceId = trace?.ToString("N"),
        Timestamp = timestamp,
    };

    private static EndpointCallLog Request(Guid trace, DateTime timestamp) => new()
    {
        Method = "POST",
        RouteTemplate = "api/orders",
        Operation = "PlaceOrder",
        Outcome = AdapterCallOutcome.Success,
        StatusCode = 200,
        MachineName = "srv",
        DurationMs = 30,
        TraceId = trace,
        Timestamp = timestamp,
    };

    private TopologyQueryService<TestContext> Service(int maxAdapterRows = TopologyQueryService<TestContext>.DefaultMaxAdapterRows) => new(
        _fixture.CreateContext(),
        _time,
        new WarpConfiguration(),
        new TopologyCache(_time),
        TopologyQueryService<TestContext>.DefaultMaxJobRows,
        maxAdapterRows);
}
