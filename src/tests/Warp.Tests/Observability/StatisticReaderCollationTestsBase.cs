using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core;
using Warp.Core.Adapters;
using Warp.Core.BackgroundServices;
using Warp.Core.Bridging;
using Warp.Core.ClientObservability;
using Warp.Core.Data.Entities;
using Warp.Core.Endpoints;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Observability;

/// <summary>
/// The read side of <see cref="CounterKeyCollationTestsBase"/>. On SQL Server two keys that carry one name (another
/// outcome, tier or family) can each be stored with their own spelling of it, and a pending <see cref="Counter"/> row
/// keeps its writer's. A reader that matched names ordinally split one queue, route or adapter in two, or lost the
/// numbers of one spelling. PostgreSQL and SQLite compare exactly: there the two spellings are two names.
/// </summary>
[GenerateDatabaseTests]
public abstract class StatisticReaderCollationTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected StatisticReaderCollationTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task GetQueueMetrics_WaitAndBacklogSpelledDifferently_AreOneQueueWhereTheDatabaseSaysSo()
    {
        await SeedAsync(
            [("qwait:Default:count", 4), ("qbacklog:default:depth", 3), ("qbacklog:DEFAULT:oldest_age_seconds", 42)],
            [("qwait:default:dur", 2000)]);

        var result = await new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetQueueMetrics();

        if (!IsSqlServer())
        {
            result.Queues.Select(x => x.Queue).ShouldBe(["Default", "default"], ignoreOrder: true);

            return;
        }

        var queue = result.Queues.ShouldHaveSingleItem();
        queue.Queue.ShouldBe("Default");
        queue.ClaimedCount.ShouldBe(4);
        queue.AvgWaitMs.ShouldBe(500);
        queue.BacklogDepth.ShouldBe(3);
        queue.OldestAgeSeconds.ShouldBe(42);
    }

    [TimedFact]
    public async Task GetJobExecutionMetrics_OutcomesSpelledDifferently_AreOneTypeWhereTheDatabaseSaysSo()
    {
        await SeedAsync([("jobstat:type:MyJob:succeeded", 3)], [("jobstat:type:myjob:failed", 1)]);

        var result = await new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetJobExecutionMetrics();

        result.ByType.Count.ShouldBe(IsSqlServer() ? 1 : 2);
        result.ByType[0].Identifier.ShouldBe("MyJob");
        result.ByType[0].ExecutedCount.ShouldBe(IsSqlServer() ? 4 : 3);
        result.ByType[0].ErrorCount.ShouldBe(IsSqlServer() ? 1 : 0);
    }

    [TimedFact]
    public async Task GetBridgeQueue_WarpQueueWaitStoredInAnotherCase_IsReadWhereTheDatabaseSaysSo()
    {
        var suffix = MetricTiers.Suffix(MetricTier.Fine, DateTime.UtcNow, 5);
        await SeedAsync(
            [(QueueWaitKeys.History("Orders", QueueWaitKeys.CountToken, suffix), 6)],
            [(QueueWaitKeys.PctHistory("ORDERS", 500, suffix), 6)]);
        var listener = new BridgeListenerRegistration("sqs:orders", "sqs", "queue-address", "orders", []);
        var service = new BridgeQueueQueryService(_fixture.CreateContext(), [listener], [], TimeProvider.System, new WarpConfiguration());

        var detail = await service.GetAsync(BridgeQueueKeys.QueueId("sqs", "queue-address"), 1, Ct);

        var wait = detail.ShouldNotBeNull().WarpQueues.ShouldHaveSingleItem();
        wait.Claimed.ShouldBe(IsSqlServer() ? 6 : 0);
        wait.WaitP95Ms.HasValue.ShouldBe(IsSqlServer());
    }

    [TimedFact]
    public async Task GetEndpointDetail_OutcomesAndHistorySpelledDifferently_AreOneRouteWhereTheDatabaseSaysSo()
    {
        const string stored = "GET /Orders";
        const string requested = "GET /orders";
        var hour = EndpointCounterKeys.HourBucket(DateTime.UtcNow);
        await SeedAsync(
            [(EndpointCounterKeys.Total(stored, "success"), 2), (EndpointCounterKeys.History(stored, "success", hour), 2)],
            [(EndpointCounterKeys.Total(requested, "failed"), 1), (EndpointCounterKeys.History(requested, "failed", hour), 1)]);
        var id = (await Endpoints().GetEndpoints(Ct)).Single(x => string.Equals(x.Route, IsSqlServer() ? stored : requested, StringComparison.Ordinal)).Id;

        var detail = await Endpoints().GetEndpointDetail(id, Ct);

        detail.ShouldNotBeNull();
        detail.TotalCalls.ShouldBe(IsSqlServer() ? 3 : 1);
        detail.ErrorCount.ShouldBe(1);
        detail.History.ShouldHaveSingleItem().Calls.ShouldBe(IsSqlServer() ? 3 : 1);
    }

    [TimedFact]
    public async Task GetAdapters_CountersSpelledUnlikeTheDefinition_CountForItWhereTheDatabaseSaysSo()
    {
        await SeedAdapterAsync();

        var adapter = (await new AdapterQueryService<TestContext>(_fixture.CreateContext()).GetAdapters(Ct)).ShouldHaveSingleItem();

        adapter.Name.ShouldBe("payments");
        adapter.TotalCalls.ShouldBe(IsSqlServer() ? 3 : 1);
        adapter.ErrorCount.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetAdapterDetail_CountersSpelledUnlikeTheDefinition_CountForItWhereTheDatabaseSaysSo()
    {
        await SeedAdapterAsync();

        var detail = await new AdapterQueryService<TestContext>(_fixture.CreateContext()).GetAdapterDetail("payments", Ct);

        detail.ShouldNotBeNull();
        detail.TotalCalls.ShouldBe(IsSqlServer() ? 3 : 1);
        detail.ErrorCount.ShouldBe(1);
        detail.History.ShouldHaveSingleItem().Calls.ShouldBe(IsSqlServer() ? 3 : 1);
    }

    [TimedFact]
    public async Task GetClientSummary_PendingNameSpelledDifferently_AddsToTheStoredNameWhereTheDatabaseSaysSo()
    {
        var error = ClientEventKeys.TypeToken(ClientEventType.Error);
        await SeedAsync([(ClientEventKeys.NameTotal(error, "TypeError"), 2)], [(ClientEventKeys.NameTotal(error, "typeerror"), 3)]);

        var summary = await new ClientEventQueryService<TestContext>(_fixture.CreateContext()).GetSummary(application: null, Ct);

        summary.TopErrors.Sum(x => x.Count).ShouldBe(5);
        summary.TopErrors.Count.ShouldBe(IsSqlServer() ? 1 : 2);
        summary.TopErrors.ShouldContain(x => string.Equals(x.Name, "TypeError", StringComparison.Ordinal));
    }

    [TimedFact]
    public async Task GetCounters_PendingKeySpelledDifferently_AddsToTheStoredKeyWhereTheDatabaseSaysSo()
    {
        await SeedAsync([("custom:Alpha", 2)], [("custom:alpha", 3)]);

        var counters = await new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetCounters();

        counters.Sum(x => x.Value).ShouldBe(5);
        counters.Count.ShouldBe(IsSqlServer() ? 1 : 2);
        counters[0].Key.ShouldBe("custom:Alpha");
    }

    [TimedFact]
    public async Task GetCountersHistory_TiersSpelledDifferently_AreOnePointWhereTheDatabaseSaysSo()
    {
        var now = DateTime.UtcNow;
        await SeedAsync(
            [("custom:Alpha" + MetricTiers.Suffix(MetricTier.Hourly, now, 5), 2)],
            [("custom:alpha" + MetricTiers.Suffix(MetricTier.Fine, now, 5), 3)]);

        var points = await new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetCountersHistory(hours: 3);

        points.Sum(x => x.Value).ShouldBe(5);
        points.Count.ShouldBe(IsSqlServer() ? 1 : 2);
    }

    // The page groups rows by the exact name in the key: one queue's keys of both families carry one spelling of it.
    [TimedFact]
    public async Task GetCounters_OneQueueSpelledDifferentlyAcrossFamilies_HasOneNameWhereTheDatabaseSaysSo()
    {
        await SeedAsync([("qwait:Default:count", 4), ("qbacklog:default:depth", 3)], [("qwait:default:dur", 2000)]);

        var counters = await new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetCounters();

        counters.Count.ShouldBe(3);
        counters.Select(x => x.Key.Split(':')[1]).Distinct(StringComparer.Ordinal).Count().ShouldBe(IsSqlServer() ? 1 : 2);
        counters.Select(x => x.Key.Split(':')[0]).ShouldBe(["qbacklog", "qwait", "qwait"], ignoreOrder: true);
        counters.Sum(x => x.Value).ShouldBe(2007);
    }

    [TimedFact]
    public async Task GetCountersHistory_OneQueueSpelledDifferentlyAcrossTokens_HasOneNameWhereTheDatabaseSaysSo()
    {
        var suffix = MetricTiers.Suffix(MetricTier.Fine, DateTime.UtcNow, 5);
        await SeedAsync([("qwait:Default:hist:count" + suffix, 4)], [("qwait:default:hist:dur" + suffix, 2000)]);

        var points = await new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetCountersHistory(hours: 3);

        points.Count.ShouldBe(2);
        points.Select(x => x.Key.Split(':')[1]).Distinct(StringComparer.Ordinal).Count().ShouldBe(IsSqlServer() ? 1 : 2);
    }

    // A space inside a key is significant on every database: two keys, two routes, in the list as in the detail.
    [TimedFact]
    public async Task GetEndpoints_RoutesDifferingInATrailingSpace_StayTwoRoutes()
    {
        await SeedAsync([("endpoint:GET /orders:success", 2), ("endpoint:GET /orders :success", 3)], []);

        var endpoints = await Endpoints().GetEndpoints(Ct);

        endpoints.Select(x => x.TotalCalls).ShouldBe([2, 3], ignoreOrder: true);
    }

    [TimedFact]
    public async Task GetAdapterDetail_OperationNamedLikeTheAdapter_KeepsItsOwnSpelling()
    {
        var context = _fixture.CreateContext();
        context.Set<AdapterDefinition>().Add(new AdapterDefinition { Name = "github", FirstSeenAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        await context.SaveChangesAsync(Ct);
        await SeedAsync(
            [(AdapterCounterKeys.Total("github", "success"), 2), (AdapterCounterKeys.Operation("github", "GitHub", "success"), 2), (AdapterCounterKeys.Group("github", "GITHUB", "success"), 2)],
            []);

        var detail = await new AdapterQueryService<TestContext>(_fixture.CreateContext()).GetAdapterDetail("github", Ct);

        detail.ShouldNotBeNull();
        detail.Operations.ShouldHaveSingleItem().Operation.ShouldBe("GitHub");
        detail.Groups.ShouldHaveSingleItem().Group.ShouldBe("GITHUB");
    }

    [TimedFact]
    public async Task GetAdapterStatsByApplication_NamesSpelledDifferently_AreOneRowWhereTheDatabaseSaysSo()
    {
        await SeedAsync([(AdapterCounterKeys.AppTotal("Shop", "Payments", "success"), 2)], [(AdapterCounterKeys.AppTotal("shop", "payments", "failed"), 1)]);

        var rows = await new AdapterQueryService<TestContext>(_fixture.CreateContext()).GetAdapterStatsByApplication("shop", Ct);

        rows.ShouldHaveSingleItem().Calls.ShouldBe(IsSqlServer() ? 3 : 1);
        rows[0].Errors.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetAdapterApplications_NameSpelledDifferently_IsListedOnceWhereTheDatabaseSaysSo()
    {
        await SeedAsync([(AdapterCounterKeys.AppTotal("Shop", "payments", "success"), 2)], [(AdapterCounterKeys.AppTotal("shop", "payments", "failed"), 1)]);

        var applications = await new AdapterQueryService<TestContext>(_fixture.CreateContext()).GetApplications(Ct);

        applications.ShouldBe(IsSqlServer() ? ["Shop"] : ["Shop", "shop"]);
    }

    [TimedFact]
    public async Task GetEndpointStatsByApplication_NamesSpelledDifferently_AreOneRowWhereTheDatabaseSaysSo()
    {
        await SeedAsync([(EndpointCounterKeys.AppTotal("Shop", "GET /Orders", "success"), 2)], [(EndpointCounterKeys.AppTotal("shop", "GET /orders", "failed"), 1)]);

        var rows = await Endpoints().GetEndpointStatsByApplication("shop", Ct);

        rows.ShouldHaveSingleItem().Calls.ShouldBe(IsSqlServer() ? 3 : 1);
        rows[0].Errors.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetEndpointApplications_NameSpelledDifferently_IsListedOnceWhereTheDatabaseSaysSo()
    {
        await SeedAsync([(EndpointCounterKeys.AppTotal("Shop", "GET /orders", "success"), 2)], [(EndpointCounterKeys.AppTotal("shop", "GET /orders", "failed"), 1)]);

        var applications = await Endpoints().GetApplications(Ct);

        applications.ShouldBe(IsSqlServer() ? ["Shop"] : ["Shop", "shop"]);
    }

    [TimedFact]
    public async Task GetClientApplications_NameSpelledDifferently_IsListedOnceWhereTheDatabaseSaysSo()
    {
        await SeedAsync(
            [(ClientEventKeys.AppTypeTotal("Shop", ClientEventKeys.TypeToken(ClientEventType.Error)), 2)],
            [(ClientEventKeys.AppTypeTotal("shop", ClientEventKeys.TypeToken(ClientEventType.Log)), 1)]);

        var applications = await new ClientEventQueryService<TestContext>(_fixture.CreateContext()).GetApplications(Ct);

        applications.ShouldBe(IsSqlServer() ? ["Shop"] : ["Shop", "shop"]);
    }

    // The listener's identity, gauge and service instance were written under another spelling of its name.
    [TimedFact]
    public async Task ListBridgeQueues_ListenerStateSpelledDifferently_IsTheListenersWhereTheDatabaseSaysSo()
    {
        var now = DateTime.UtcNow;
        var serverId = Guid.NewGuid();
        var written = new BridgeListenerRegistration("SQS:Orders", "sqs", "queue-address", null, []);
        var context = _fixture.CreateContext();
        context.Set<Server>().Add(new Server { Id = serverId, ServerName = "srv", StartedTime = now, LastHeartbeatTime = now });
        context.Set<BackgroundServiceDefinition>().Add(new BackgroundServiceDefinition { Name = written.Name, DeclaredScope = ServiceScope.PerServer, FirstSeenAt = now, LastSeenAt = now });
        context.Set<BackgroundServiceInstance>().Add(new BackgroundServiceInstance { ServerId = serverId, ServiceName = written.Name, DeclaredScope = ServiceScope.PerServer, Status = BackgroundServiceStatus.Running, StartedAt = now, LastHeartbeatAt = now });
        await context.SaveChangesAsync(Ct);
        var lastReceive = new DateTimeOffset(now).ToUnixTimeMilliseconds();
        await SeedAsync([(BridgeListenerStats.Identity(written), lastReceive), (BridgeListenerStats.LastReceive(written.Name), lastReceive)], []);

        var queue = (await Bridges(written with { Name = "sqs:orders" }).ListAsync(1, Ct)).ShouldHaveSingleItem();

        queue.Listeners.Count.ShouldBe(IsSqlServer() ? 1 : 2);
        var listener = queue.Listeners.Single(x => string.Equals(x.Name, "sqs:orders", StringComparison.Ordinal));
        listener.Instances.ShouldBe(IsSqlServer() ? 1 : 0);
        listener.LastReceiveAt.HasValue.ShouldBe(IsSqlServer());
    }

    // Broker names can be case sensitive: two addresses are two queues whatever the database makes of the names.
    [TimedFact]
    public async Task ListBridgeQueues_TwoQueuesWhoseListenersDifferOnlyInCase_AreBothListed()
    {
        var upper = new BridgeListenerRegistration("sqs:Orders", "sqs", "https://queue.example/Orders", null, []);
        var lower = new BridgeListenerRegistration("sqs:orders", "sqs", "https://queue.example/orders", null, []);

        var queues = await Bridges(upper, lower).ListAsync(1, Ct);

        queues.Select(x => x.Address).ShouldBe([upper.Address, lower.Address], ignoreOrder: true);
        queues.ShouldAllBe(x => x.Listeners.Count == 1);
    }

    private BridgeQueueQueryService Bridges(params BridgeListenerRegistration[] listeners)
        => new(_fixture.CreateContext(), listeners, [], TimeProvider.System, new WarpConfiguration());

    private EndpointQueryService<TestContext> Endpoints() => new(_fixture.CreateContext());

    private bool IsSqlServer() => _fixture.CreateContext().Database.IsSqlServer();

    private async Task SeedAdapterAsync()
    {
        var hour = AdapterCounterKeys.HourBucket(DateTime.UtcNow);
        var context = _fixture.CreateContext();
        context.Set<AdapterDefinition>().Add(new AdapterDefinition { Name = "payments", FirstSeenAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        await context.SaveChangesAsync(Ct);
        await SeedAsync(
            [(AdapterCounterKeys.Total("Payments", "success"), 2), (AdapterCounterKeys.History("Payments", "success", hour), 2)],
            [(AdapterCounterKeys.Total("payments", "failed"), 1), (AdapterCounterKeys.History("payments", "failed", hour), 1)]);
    }

    private async Task SeedAsync((string Key, long Value)[] statistics, (string Key, int Value)[] counters)
    {
        var context = _fixture.CreateContext();
        context.Set<Statistic>().AddRange(statistics.Select(x => new Statistic { Key = x.Key, Value = x.Value }));
        context.Set<Counter>().AddRange(counters.Select(x => new Counter { Key = x.Key, Value = x.Value }));
        await context.SaveChangesAsync(Ct);
    }
}
