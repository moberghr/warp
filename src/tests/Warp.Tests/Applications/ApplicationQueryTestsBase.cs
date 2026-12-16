using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Applications;

/// <summary>
/// Batch 7 coverage for <see cref="ApplicationQueryService{TContext}"/>: the unified instance roster
/// (Server ∪ ApplicationInstance → InstanceView), per-app detail + version/environment spread, single
/// instance detail with recent lifecycle events, live-vs-stale classification, and resolution in an
/// AddWarp-only (no server) DI graph.
/// </summary>
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class ApplicationQueryTestsBase : IAsyncLifetime
{
    private static readonly TimeSpan StaleGrace = TimeSpan.FromMinutes(2);

    private readonly IDatabaseFixture _fixture;

    protected ApplicationQueryTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task GetApplications_GroupsInstancesAcrossBothTables_WithCountsAndLiveness()
    {
        // "orders": one live server + one stale non-server instance.
        await InsertServerAsync("orders", version: "1.0.0", environment: "prod", live: true, cpu: 12.5, memory: 1000);
        await InsertInstanceAsync("orders", version: "1.1.0", environment: "prod", live: false, cpu: 99, memory: 9999);

        // "billing": one live non-server instance.
        await InsertInstanceAsync("billing", version: "2.0.0", environment: "staging", live: true, cpu: 5, memory: 500);

        // A server WITHOUT an application must not participate (feature is opt-in).
        await InsertServerAsync(application: null, version: null, environment: null, live: true, cpu: 1, memory: 1);

        var roster = await CreateService().GetApplications(Ct);

        roster.Count.ShouldBe(2);

        var orders = roster.Single(x => string.Equals(x.Name, "orders", StringComparison.Ordinal));
        orders.InstanceCount.ShouldBe(2);
        orders.LiveInstanceCount.ShouldBe(1);

        // Only the live server reports CPU/RAM toward the rollup; the stale instance is excluded.
        orders.TotalCpuUsagePercent.ShouldBe(12.5);
        orders.TotalMemoryWorkingSetBytes.ShouldBe(1000);
        orders.Versions.ShouldBe(["1.0.0", "1.1.0"]);
        orders.Environments.ShouldBe(["prod"]);

        var billing = roster.Single(x => string.Equals(x.Name, "billing", StringComparison.Ordinal));
        billing.InstanceCount.ShouldBe(1);
        billing.LiveInstanceCount.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetApplicationDetail_ReturnsUnifiedInstances_WithServerFlagAndSpread()
    {
        await InsertServerAsync("orders", version: "1.0.0", environment: "prod", live: true, cpu: 10, memory: 100);
        await InsertInstanceAsync("orders", version: "1.1.0", environment: "test", live: true, cpu: 20, memory: 200);

        var detail = await CreateService().GetApplicationDetail("orders", Ct);

        detail.ShouldNotBeNull();
        detail!.Name.ShouldBe("orders");
        detail.Instances.Count.ShouldBe(2);
        detail.Instances.Count(x => x.IsServer).ShouldBe(1);
        detail.Instances.Count(x => !x.IsServer).ShouldBe(1);
        detail.Instances.ShouldAllBe(x => string.Equals(x.Application, "orders", StringComparison.Ordinal));
        detail.Versions.ShouldBe(["1.0.0", "1.1.0"]);
        detail.Environments.ShouldBe(["prod", "test"]);
    }

    [TimedFact]
    public async Task GetApplicationDetail_UnknownApplication_ReturnsNull()
    {
        await InsertInstanceAsync("orders", version: null, environment: null, live: true, cpu: null, memory: null);

        (await CreateService().GetApplicationDetail("nope", Ct)).ShouldBeNull();
    }

    [TimedFact]
    public async Task GetInstanceDetail_NonServerInstance_ReturnsViewAndRecentEvents()
    {
        var instanceId = await InsertInstanceAsync("orders", version: "1.0.0", environment: "prod", live: true, cpu: 7, memory: 70);
        await InsertLogAsync(instanceId, "orders", ApplicationInstanceEventType.Registered, DateTime.UtcNow.AddMinutes(-2));
        await InsertLogAsync(instanceId, "orders", ApplicationInstanceEventType.HeartbeatLost, DateTime.UtcNow.AddMinutes(-1));

        // A log for a DIFFERENT instance must not leak into this timeline.
        await InsertLogAsync(Guid.NewGuid(), "orders", ApplicationInstanceEventType.Stopped, DateTime.UtcNow);

        var detail = await CreateService().GetInstanceDetail("orders", instanceId, Ct);

        detail.ShouldNotBeNull();
        detail!.Instance.Id.ShouldBe(instanceId);
        detail.Instance.IsServer.ShouldBeFalse();
        detail.Instance.IsLive.ShouldBeTrue();
        detail.RecentEvents.Count.ShouldBe(2);

        // Newest first.
        detail.RecentEvents[0].EventType.ShouldBe(ApplicationInstanceEventType.HeartbeatLost);
        detail.RecentEvents[1].EventType.ShouldBe(ApplicationInstanceEventType.Registered);
    }

    [TimedFact]
    public async Task GetInstanceDetail_ServerInstance_ReturnsServerView()
    {
        var serverId = await InsertServerAsync("orders", version: "1.0.0", environment: "prod", live: true, cpu: 3, memory: 30);

        var detail = await CreateService().GetInstanceDetail("orders", serverId, Ct);

        detail.ShouldNotBeNull();
        detail!.Instance.Id.ShouldBe(serverId);
        detail.Instance.IsServer.ShouldBeTrue();
        detail.Instance.Version.ShouldBe("1.0.0");
    }

    [TimedFact]
    public async Task GetInstanceDetail_UnknownInstance_ReturnsNull()
    {
        await InsertInstanceAsync("orders", version: null, environment: null, live: true, cpu: null, memory: null);

        (await CreateService().GetInstanceDetail("orders", Guid.NewGuid(), Ct)).ShouldBeNull();
    }

    [TimedFact]
    public async Task GetApplications_FrontendOnly_IsListedFromItsEventsWithNoInstances()
    {
        var now = DateTime.UtcNow;
        var lastReceived = now.AddMinutes(-1);
        await InsertClientEventsAsync(
            ClientEvent("shop-web", ClientEventType.Vital, lastReceived, release: "1.4.2"),
            ClientEvent("shop-web", ClientEventType.Error, now.AddMinutes(-10), release: "1.4.1"),
            ClientEvent("shop-web", ClientEventType.Error, now.AddMinutes(-20), release: null),
            ClientEvent("shop-web", ClientEventType.Error, now.AddHours(-3), release: "1.4.0"),
            ClientEvent("admin-web", ClientEventType.Log, now.AddMinutes(-2), release: null),
            ClientEvent(application: null, ClientEventType.Log, now.AddMinutes(-2), release: null));

        var roster = await CreateService().GetApplications(Ct);

        roster.Select(x => x.Name).ShouldBe(["admin-web", "shop-web"]);

        var shop = roster[1];
        shop.InstanceCount.ShouldBe(0);
        shop.LiveInstanceCount.ShouldBe(0);
        shop.TotalCpuUsagePercent.ShouldBeNull();
        shop.Versions.ShouldBeEmpty();

        var client = shop.Client.ShouldNotBeNull();
        client.LastEventAt.ShouldBe(lastReceived, TimeSpan.FromMilliseconds(1));
        client.IsLive.ShouldBeTrue();

        // The three-hour-old error is outside the count window, but its release is still one of the latest.
        client.EventCount.ShouldBe(3);
        client.ErrorCount.ShouldBe(2);
        client.CountsAreCapped.ShouldBeFalse();
        client.Releases.ShouldBe(["1.4.2", "1.4.1", "1.4.0"]);

        var detail = (await CreateService().GetApplicationDetail("shop-web", Ct)).ShouldNotBeNull();
        detail.Instances.ShouldBeEmpty();
        detail.Client.ShouldNotBeNull().EventCount.ShouldBe(3);
    }

    [TimedFact]
    public async Task GetApplications_FrontendSharesABackendsName_IsOneRowWithSeparateFacts()
    {
        await InsertServerAsync("shop", version: "2.0.0", environment: "prod", live: true, cpu: 10, memory: 100);
        await InsertInstanceAsync("billing", version: null, environment: null, live: true, cpu: null, memory: null);
        await InsertClientEventsAsync(ClientEvent("shop", ClientEventType.Error, DateTime.UtcNow.AddMinutes(-1), release: "web-7"));

        var roster = await CreateService().GetApplications(Ct);

        roster.Select(x => x.Name).ShouldBe(["billing", "shop"]);
        roster[0].Client.ShouldBeNull();

        var shop = roster[1];
        shop.InstanceCount.ShouldBe(1);
        shop.LiveInstanceCount.ShouldBe(1);
        shop.Versions.ShouldBe(["2.0.0"]);
        shop.Client.ShouldNotBeNull().Releases.ShouldBe(["web-7"]);

        var detail = (await CreateService().GetApplicationDetail("shop", Ct)).ShouldNotBeNull();
        detail.Instances.Count.ShouldBe(1);
        detail.Client.ShouldNotBeNull().ErrorCount.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetApplications_FrontendNameDiffersOnlyInCase_IsThatApplicationsClientPart()
    {
        // A data-app name is stored in lowercase, a process keeps its spelling. "admin-ui" is not "Admin".
        await InsertServerAsync("Shop-Api", version: "2.0.0", environment: "prod", live: true, cpu: 10, memory: 100);
        await InsertServerAsync("Admin", version: null, environment: null, live: true, cpu: null, memory: null);
        await InsertClientEventsAsync(
            ClientEvent("shop-api", ClientEventType.Error, DateTime.UtcNow.AddMinutes(-1), release: "web-7"),
            ClientEvent("admin-ui", ClientEventType.Log, DateTime.UtcNow.AddMinutes(-1), release: null));

        var roster = await CreateService().GetApplications(Ct);

        roster.Select(x => x.Name).ShouldBe(["Admin", "Shop-Api", "admin-ui"]);
        roster[0].Client.ShouldBeNull();
        roster[1].InstanceCount.ShouldBe(1);
        roster[1].Client.ShouldNotBeNull().Name.ShouldBe("shop-api");
        roster[2].InstanceCount.ShouldBe(0);
        roster[2].Client.ShouldNotBeNull().Name.ShouldBe("admin-ui");
    }

    [TimedFact]
    public async Task GetApplicationDetail_FrontendNameDiffersOnlyInCase_HasTheInstancesAndTheClientPart()
    {
        await InsertServerAsync("Shop-Api", version: "2.0.0", environment: "prod", live: true, cpu: 10, memory: 100);
        await InsertClientEventsAsync(ClientEvent("shop-api", ClientEventType.Error, DateTime.UtcNow.AddMinutes(-1), release: "web-7"));

        var detail = (await CreateService().GetApplicationDetail("Shop-Api", Ct)).ShouldNotBeNull();

        detail.Name.ShouldBe("Shop-Api");
        detail.Instances.Count.ShouldBe(1);
        var client = detail.Client.ShouldNotBeNull();
        client.Name.ShouldBe("shop-api");
        client.ErrorCount.ShouldBe(1);

        // The frontend's own spelling opens the same application.
        var byClientName = (await CreateService().GetApplicationDetail("shop-api", Ct)).ShouldNotBeNull();
        byClientName.Name.ShouldBe("Shop-Api");
        byClientName.Instances.Count.ShouldBe(1);
        byClientName.Client.ShouldNotBeNull().Name.ShouldBe("shop-api");
    }

    [TimedFact]
    public async Task GetApplicationDetail_TwoApplicationsDifferOnlyInCase_EachHasItsOwnInstances()
    {
        var upper = await InsertServerAsync("Shop-Api", version: "2.0.0", environment: "prod", live: true, cpu: 10, memory: 100);
        var lower = await InsertInstanceAsync("shop-api", version: "1.0.0", environment: "prod", live: true, cpu: 10, memory: 100);

        var byUpper = (await CreateService().GetApplicationDetail("Shop-Api", Ct)).ShouldNotBeNull();
        byUpper.Name.ShouldBe("Shop-Api");
        byUpper.Instances.ShouldHaveSingleItem().Id.ShouldBe(upper);

        var byLower = (await CreateService().GetApplicationDetail("shop-api", Ct)).ShouldNotBeNull();
        byLower.Name.ShouldBe("shop-api");
        byLower.Instances.ShouldHaveSingleItem().Id.ShouldBe(lower);
    }

    [TimedFact]
    public async Task GetApplicationDetail_OtherApplications_LoadsOnlyItsOwnInstances()
    {
        await InsertServerAsync("shop", version: null, environment: null, live: true, cpu: 10, memory: 100);
        await InsertInstanceAsync("shop", version: null, environment: null, live: true, cpu: 10, memory: 100);
        await InsertServerAsync("admin", version: null, environment: null, live: true, cpu: 10, memory: 100);
        await InsertInstanceAsync("billing", version: null, environment: null, live: true, cpu: 10, memory: 100);

        var statements = await ObserveAsync(async x => (await x.GetApplicationDetail("SHOP", Ct)).ShouldNotBeNull().Instances.Count.ShouldBe(2));

        statements.InstanceRows.ShouldBe(2);
    }

    [TimedFact]
    public async Task GetApplications_ReleasesDifferingOnlyInCase_AreTwoReleases()
    {
        var now = DateTime.UtcNow;
        await InsertClientEventsAsync(
            ClientEvent("shop-web", ClientEventType.Log, now.AddMinutes(-1), release: "1.0-rc"),
            ClientEvent("shop-web", ClientEventType.Log, now.AddMinutes(-2), release: "1.0-RC"));

        var client = (await CreateService().GetApplications(Ct)).ShouldHaveSingleItem().Client.ShouldNotBeNull();

        client.Releases.ShouldBe(["1.0-rc", "1.0-RC"]);
    }

    [TimedFact]
    public async Task GetApplications_MoreFrontends_ReadsNoMoreStatements()
    {
        var now = DateTime.UtcNow;
        await InsertClientEventsAsync(ClientEvent("a-web", ClientEventType.Log, now.AddMinutes(-1), release: "1"));
        var one = await CountStatementsAsync(x => x.GetApplications(Ct));

        await InsertClientEventsAsync(
            ClientEvent("b-web", ClientEventType.Error, now.AddMinutes(-1), release: "1"),
            ClientEvent("c-web", ClientEventType.Event, now.AddMinutes(-1), release: null));
        var three = await CountStatementsAsync(x => x.GetApplications(Ct));

        three.ShouldBe(one);
    }

    [TimedFact]
    public async Task GetApplications_MoreFrontendsThanOneStatementCovers_ListsEveryOne()
    {
        // Two full statements of names, and one more name after them.
        var now = DateTime.UtcNow;
        var names = Enumerable.Range(0, (ClientApplicationReader.NamesPerStatement * 2) + 1)
            .Select(x => $"web-{x:D2}")
            .ToList();
        await InsertClientEventsAsync([.. names.Select((x, i) => ClientEvent(x, i % 2 == 0 ? ClientEventType.Error : ClientEventType.Log, now.AddMinutes(-1), release: x))]);

        var roster = await CreateService().GetApplications(Ct);

        roster.Select(x => x.Name).ShouldBe(names);
        roster.Select(x => x.Client!.Releases[0]).ShouldBe(names);
        roster.Select(x => x.Client!.EventCount).ShouldAllBe(x => x == 1);
        roster.Select(x => x.Client!.ErrorCount).ShouldBe(names.Select((_, i) => i % 2 == 0 ? 1 : 0));
    }

    [TimedFact]
    public async Task GetApplications_QuietFrontend_StaysListedAndIsNotLive()
    {
        var lastReceived = DateTime.UtcNow.AddHours(-5);
        await InsertClientEventsAsync(ClientEvent("shop-web", ClientEventType.Event, lastReceived, release: "1.0.0"));

        var client = (await CreateService().GetApplications(Ct)).ShouldHaveSingleItem().Client.ShouldNotBeNull();

        client.IsLive.ShouldBeFalse();
        client.LastEventAt.ShouldBe(lastReceived, TimeSpan.FromMilliseconds(1));
        client.EventCount.ShouldBe(0);
        client.ErrorCount.ShouldBe(0);
        client.Releases.ShouldBe(["1.0.0"]);
    }

    [TimedFact]
    public async Task GetApplications_BrowserClockBehind_LastEventIsTheReceiveTime()
    {
        // The newest event by the browsers' clocks was received ten hours ago; the one received just now comes from a
        // browser whose clock is twelve hours behind.
        var now = DateTime.UtcNow;
        await InsertClientEventsAsync(
            ClientEvent("shop-web", ClientEventType.Log, now.AddHours(-10), release: null),
            ClientEvent("shop-web", ClientEventType.Log, receivedAt: now, release: null, timestamp: now.AddHours(-12)));

        var client = (await CreateService().GetApplications(Ct)).ShouldHaveSingleItem().Client.ShouldNotBeNull();

        client.LastEventAt.ShouldBe(now, TimeSpan.FromMilliseconds(1));
        client.IsLive.ShouldBeTrue();
    }

    [TimedFact]
    public async Task ClientApplicationReader_MoreEventsThanOneReadCounts_SaysTheCountsAreCapped()
    {
        var now = DateTime.UtcNow;
        await InsertClientEventsAsync(
            ClientEvent("shop-web", ClientEventType.Log, now.AddMinutes(-1), release: null),
            ClientEvent("shop-web", ClientEventType.Log, now.AddMinutes(-2), release: null),
            ClientEvent("shop-web", ClientEventType.Error, now.AddMinutes(-3), release: null));

        var capped = await ClientApplicationReader.Get(_fixture.CreateContext(), "shop-web", now, Ct, maxCountedEvents: 2);
        capped.ShouldNotBeNull().EventCount.ShouldBe(2);
        capped.CountsAreCapped.ShouldBeTrue();

        var exact = await ClientApplicationReader.Get(_fixture.CreateContext(), "shop-web", now, Ct, maxCountedEvents: 3);
        exact.ShouldNotBeNull().EventCount.ShouldBe(3);
        exact.CountsAreCapped.ShouldBeFalse();
    }

    [TimedFact]
    public async Task GetApplications_NoClientEvents_NoProcesses_IsEmpty()
    {
        (await CreateService().GetApplications(Ct)).ShouldBeEmpty();
        (await CreateService().GetApplicationDetail("shop-web", Ct)).ShouldBeNull();
    }

    private static ClientEventLog ClientEvent(string? application, ClientEventType type, DateTime receivedAt, string? release, DateTime? timestamp = null)
    {
        return new ClientEventLog
        {
            Application = application,
            Type = type,
            Release = release,
            Timestamp = timestamp ?? receivedAt,
            ReceivedAt = receivedAt,
        };
    }

    private async Task InsertClientEventsAsync(params ClientEventLog[] events)
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<ClientEventLog>().AddRange(events);

        await ctx.SaveChangesAsync(Ct);
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private ApplicationQueryService<TestContext> CreateService()
    {
        return new ApplicationQueryService<TestContext>(
            _fixture.CreateContext(),
            TimeProvider.System,
            Options.Create(new WarpConfiguration { ApplicationInstanceStaleGrace = StaleGrace }));
    }

    private async Task<int> CountStatementsAsync(Func<ApplicationQueryService<TestContext>, Task> act) => (await ObserveAsync(act)).Count;

    private async Task<StatementCounter> ObserveAsync(Func<ApplicationQueryService<TestContext>, Task> act)
    {
        var counter = new StatementCounter();
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();
        await using var ctx = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(counter).Options);

        await act(new ApplicationQueryService<TestContext>(ctx, TimeProvider.System, Options.Create(new WarpConfiguration { ApplicationInstanceStaleGrace = StaleGrace })));

        return counter;
    }

    private async Task<Guid> InsertServerAsync(string? application, string? version, string? environment, bool live, double? cpu, long? memory)
    {
        var id = Guid.NewGuid();
        var heartbeat = live ? DateTime.UtcNow.AddSeconds(-5) : DateTime.UtcNow.Subtract(StaleGrace).AddMinutes(-5);

        var ctx = _fixture.CreateContext();
        ctx.Set<Server>().Add(new Server
        {
            Id = id,
            ServerName = "host-" + id.ToString("N")[..6],
            Application = application,
            Version = version,
            Environment = environment,
            StartedTime = DateTime.UtcNow.AddHours(-1),
            LastHeartbeatTime = heartbeat,
            CpuUsagePercent = cpu,
            MemoryWorkingSetBytes = memory,
        });

        await ctx.SaveChangesAsync(Ct);

        return id;
    }

    private async Task<Guid> InsertInstanceAsync(string application, string? version, string? environment, bool live, double? cpu, long? memory)
    {
        var id = Guid.NewGuid();
        var heartbeat = live ? DateTime.UtcNow.AddSeconds(-5) : DateTime.UtcNow.Subtract(StaleGrace).AddMinutes(-5);

        var ctx = _fixture.CreateContext();
        ctx.Set<ApplicationInstance>().Add(new ApplicationInstance
        {
            Id = id,
            ApplicationName = application,
            MachineName = "host-" + id.ToString("N")[..6],
            StartedAt = DateTime.UtcNow.AddHours(-1),
            LastHeartbeatAt = heartbeat,
            CpuUsagePercent = cpu,
            MemoryWorkingSetBytes = memory,
            Version = version,
            Environment = environment,
        });

        await ctx.SaveChangesAsync(Ct);

        return id;
    }

    private async Task InsertLogAsync(Guid instanceId, string application, ApplicationInstanceEventType eventType, DateTime timestamp)
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<ApplicationInstanceLog>().Add(new ApplicationInstanceLog
        {
            InstanceId = instanceId,
            ApplicationName = application,
            Timestamp = timestamp,
            EventType = eventType,
        });

        await ctx.SaveChangesAsync(Ct);
    }

    private sealed class StatementCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => _count;

        /// <summary>Rows read by the statements that select whole instances, not only their names.</summary>
        public int InstanceRows { get; private set; }

        public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            if (command.CommandText.Contains("heartbeat", StringComparison.OrdinalIgnoreCase))
            {
                // The last read only finds the end.
                InstanceRows += eventData.ReadCount - 1;
            }

            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);

            return ValueTask.FromResult(result);
        }
    }
}
