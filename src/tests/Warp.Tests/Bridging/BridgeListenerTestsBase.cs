using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.Bridging;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Provider.PostgreSql;
using Warp.Provider.SqlServer;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Bridging;

// Core's bridge listener against an in-memory broker and a real database: one receive per test through
// PollOnceAsync, no running server.
[GenerateDatabaseTests]
public abstract class BridgeListenerTestsBase : IAsyncLifetime
{
    private const string Address = "memory://in";
    private const string WarpQueue = "bridge-in";

    private readonly IDatabaseFixture _fixture;
    private readonly InMemoryBridgeBroker _broker = new();
    private ServiceProvider? _provider;

    protected BridgeListenerTestsBase(IDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }
    }

    [TimedFact]
    public async Task PollOnceAsync_MappedMessage_CreatesOneJobAndAcknowledges()
    {
        AddPurchase("o-1", new() { ["tenant-hint"] = "t1" });
        var listener = CreateListener(x => x.Metadata((_, meta) => meta["tenant"] = "acme"));

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 1, Created: 1, Duplicates: 0, Unmapped: 0, Failed: 0, AcknowledgeFailures: 0));
        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.Queue.ShouldBe(WarpQueue);
        job.CurrentState.ShouldBe(State.Enqueued);
        JsonSerializer.Deserialize<BridgePurchaseEvent>(job.Message!)!.OrderId.ShouldBe("o-1");
        var metadata = Metadata(job);
        metadata[BridgeMetadataKeys.AttributePrefix + "tenant-hint"].GetString().ShouldBe("t1");
        metadata["tenant"].GetString().ShouldBe("acme");
        var inbox = await _fixture.CreateContext().Set<ReceivedMessage>().AsNoTracking().SingleAsync(CT);
        inbox.Source.ShouldBe(Address);
        _broker.Count(Address).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_MappedMessage_RecordsTheSourceFacts()
    {
        var senderJobId = Guid.NewGuid().ToString();
        var sentAt = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
        var messageId = AddPurchase("o-1", new() { [BridgeAttributeNames.WarpMessageId] = senderJobId }, sentAt: sentAt);
        var listener = CreateListener();

        await listener.PollOnceAsync(CT);

        var metadata = Metadata(await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT));
        metadata[BridgeMetadataKeys.SourceKind].GetString().ShouldBe(InMemoryBridgeBroker.Kind);
        metadata[BridgeMetadataKeys.SourceAddress].GetString().ShouldBe(Address);
        metadata[BridgeMetadataKeys.SourceMessageId].GetString().ShouldBe(messageId);
        metadata[BridgeMetadataKeys.SourceSentAt].GetDateTime().ShouldBe(sentAt);
        metadata[BridgeMetadataKeys.SourceAttempt].GetInt32().ShouldBe(1);
        metadata[BridgeMetadataKeys.SourceSenderJobId].GetString().ShouldBe(senderJobId);
        metadata.ContainsKey(BridgeMetadataKeys.SourceViaKind).ShouldBeFalse();
    }

    [TimedFact]
    public async Task PollOnceAsync_EnvelopeMapper_RecordsTheVia()
    {
        AddPurchase("o-1");
        var inner = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent");
        var listener = CreateListener(x => x.Mapper = new ViaMapper(inner));

        await listener.PollOnceAsync(CT);

        var metadata = Metadata(await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT));
        metadata[BridgeMetadataKeys.SourceViaKind].GetString().ShouldBe("topic");
        metadata[BridgeMetadataKeys.SourceViaAddress].GetString().ShouldBe("topic://t");
        metadata[BridgeMetadataKeys.SourceViaMessageId].GetString().ShouldBe("env-1");
        var inbox = await _fixture.CreateContext().Set<ReceivedMessage>().AsNoTracking().SingleAsync(CT);
        inbox.Id.ShouldBe(BridgeInboxId.Create(Address, "env-1"));
    }

    [TimedFact]
    public async Task PollOnceAsync_TraceParent_JobContinuesTheSendersTrace()
    {
        AddPurchase("o-1", traceParent: "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        var listener = CreateListener();

        await listener.PollOnceAsync(CT);

        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.TraceId.ShouldBe(new Guid("4bf92f3577b34da6a3ce929d0e0e4736"));
        job.ParentSpanId.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task PollOnceAsync_NoTraceParent_JobStartsItsOwnTrace()
    {
        AddPurchase("o-1");
        var listener = CreateListener();

        await listener.PollOnceAsync(CT);

        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.TraceId.ShouldBe(job.Id);
        job.ParentSpanId.ShouldBeNull();
    }

    [TimedFact]
    public async Task PollOnceAsync_RedeliveredMessage_CreatesNoSecondJob()
    {
        AddPurchase("o-1");
        var listener = CreateListener();
        _broker.DropAcknowledgements = true;
        _broker.RedeliverUnacknowledged = true;
        (await listener.PollOnceAsync(CT)).Created.ShouldBe(1);
        _broker.DropAcknowledgements = false;

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 1, Created: 0, Duplicates: 1, Unmapped: 0, Failed: 0, AcknowledgeFailures: 0));
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(1);
        _broker.Count(Address).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_DuplicateInBatchAlreadyInInbox_FallsBackAndCreatesOnlyTheNewJob()
    {
        AddPurchase("o-1");
        var listener = CreateListener();
        _broker.DropAcknowledgements = true;
        _broker.RedeliverUnacknowledged = true;
        (await listener.PollOnceAsync(CT)).Created.ShouldBe(1);
        _broker.DropAcknowledgements = false;
        AddPurchase("o-2");

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 2, Created: 1, Duplicates: 1, Unmapped: 0, Failed: 0, AcknowledgeFailures: 0));
        var orders = (await _fixture.CreateContext().Set<Job>().AsNoTracking().Select(x => x.Message).ToListAsync(CT))
            .Select(x => JsonSerializer.Deserialize<BridgePurchaseEvent>(x!)!.OrderId)
            .Order(StringComparer.Ordinal);
        orders.ShouldBe(["o-1", "o-2"]);
        _broker.Count(Address).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_SameWarpMessageIdTwiceInOneReceive_CreatesOneJob()
    {
        var senderJobId = Guid.NewGuid().ToString();
        AddPurchase("o-1", new() { [BridgeAttributeNames.WarpMessageId] = senderJobId });
        AddPurchase("o-1", new() { [BridgeAttributeNames.WarpMessageId] = senderJobId });
        var listener = CreateListener();

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 2, Created: 1, Duplicates: 1, Unmapped: 0, Failed: 0, AcknowledgeFailures: 0));
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(1);
        _broker.Count(Address).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_UnmappableMessage_StaysAtTheBroker()
    {
        _broker.Add(Address, "{}", new() { ["Type"] = "NobodyKnowsMe" });
        var listener = CreateListener();

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 1, Created: 0, Duplicates: 0, Unmapped: 1, Failed: 0, AcknowledgeFailures: 0));
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(0);
        (await _fixture.CreateContext().Set<ReceivedMessage>().CountAsync(CT)).ShouldBe(0);
        _broker.Count(Address).ShouldBe(1);
    }

    [TimedFact]
    public async Task PollOnceAsync_UnknownType_RecordsABridgeIssuePerQueueAndType()
    {
        _broker.Add(Address, "{\"card\":\"4111111111111111\"}", new() { ["Type"] = "NobodyKnowsMe" }, "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        var listener = CreateListener();

        await listener.PollOnceAsync(CT);

        var occurrence = await _fixture.CreateContext().Set<ErrorOccurrence>().AsNoTracking().SingleAsync(CT);
        occurrence.Source.ShouldBe(ErrorSource.Bridge);
        occurrence.ExceptionType.ShouldBe(BridgeListenerService<TestContext>.UnmappableErrorType);
        occurrence.Culprit.ShouldBe($"{Address} · NobodyKnowsMe");
        occurrence.Message.ShouldBe("unknown type 'NobodyKnowsMe'");
        occurrence.TraceId.ShouldBe(new Guid("4bf92f3577b34da6a3ce929d0e0e4736"));
        AllText(occurrence).ShouldNotContain("4111");
    }

    [TimedFact]
    public async Task PollOnceAsync_MapperThrows_RecordsItsTypeAndFramesButNotItsMessage()
    {
        _broker.Add(Address, "{\"card\":\"4111111111111111\"}", new() { ["Type"] = "PurchaseEvent" });
        var listener = CreateListener(x => x.Mapper = new ThrowingMapper());

        var outcome = await listener.PollOnceAsync(CT);

        outcome.Unmapped.ShouldBe(1);
        var occurrence = await _fixture.CreateContext().Set<ErrorOccurrence>().AsNoTracking().SingleAsync(CT);
        occurrence.Source.ShouldBe(ErrorSource.Bridge);
        occurrence.ExceptionType.ShouldBe(typeof(FormatException).FullName);
        occurrence.Culprit.ShouldBe(Address);
        occurrence.Message.ShouldBe("mapper threw FormatException");
        occurrence.Stack.ShouldNotBeNull().ShouldContain(nameof(ThrowingMapper));
        AllText(occurrence).ShouldNotContain("4111");
    }

    [TimedFact]
    public async Task PollOnceAsync_ErrorGroupingOff_RecordsNoIssue()
    {
        _broker.Add(Address, "{}", new() { ["Type"] = "NobodyKnowsMe" });
        var listener = CreateListener(warp: x => x.ErrorGroupingInterval = null);

        (await listener.PollOnceAsync(CT)).Unmapped.ShouldBe(1);

        (await _fixture.CreateContext().Set<ErrorOccurrence>().CountAsync(CT)).ShouldBe(0);
    }

    [TimedFact]
    public async Task ListAsync_AfterAReceive_ShowsTheListenerWithItsCountsAndLastReceive()
    {
        var before = DateTime.UtcNow.AddSeconds(-1);
        var senderJobId = Guid.NewGuid().ToString();
        AddPurchase("o-1", new() { [BridgeAttributeNames.WarpMessageId] = senderJobId });
        AddPurchase("o-1", new() { [BridgeAttributeNames.WarpMessageId] = senderJobId });
        AddPurchase("o-2");
        _broker.Add(Address, "{}", new() { ["Type"] = "NobodyKnowsMe" });
        var listener = CreateListener();
        await listener.PollOnceAsync(CT);

        await using var scope = _provider!.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<IBridgeListenerQueryService>().ListAsync(CT);

        var row = rows.ShouldHaveSingleItem();
        row.Name.ShouldBe(listener.Name);
        row.Kind.ShouldBe(InMemoryBridgeBroker.Kind);
        row.Address.ShouldBe(Address);
        row.Queue.ShouldBe(WarpQueue);
        row.Received.ShouldBe(2);
        row.Duplicates.ShouldBe(1);
        row.Unmapped.ShouldBe(1);
        row.LastReceiveAt.ShouldNotBeNull().ShouldBeGreaterThan(before);
        row.LastErrorAt.ShouldBeNull();
        row.State.ShouldBe(BridgeListenerStates.Stopped);   // no server runs it in this test
    }

    [TimedFact]
    public async Task ListAsync_DashboardOnlyProcess_ListsTheListenerAServerRegistered()
    {
        var listener = CreateListener();
        await listener.RegisterAsync();
        await using var dashboard = CreateServices(addListener: false);
        await using var scope = dashboard.CreateAsyncScope();
        var query = scope.ServiceProvider.GetRequiredService<IBridgeListenerQueryService>();

        var has = await query.HasListenersAsync(CT);
        var rows = await query.ListAsync(CT);

        has.ShouldBeTrue();
        var row = rows.ShouldHaveSingleItem();
        (row.Name, row.Kind, row.Address, row.Queue).ShouldBe((listener.Name, InMemoryBridgeBroker.Kind, Address, WarpQueue));
        row.LastSeenAt.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task HasListenersAsync_DashboardOnlyProcessAndNoListenerEver_IsFalse()
    {
        await using var dashboard = CreateServices(addListener: false);
        await using var scope = dashboard.CreateAsyncScope();

        (await scope.ServiceProvider.GetRequiredService<IBridgeListenerQueryService>().HasListenersAsync(CT)).ShouldBeFalse();
    }

    [TimedFact]
    public async Task MarkAsync_OnlyMovesTheGaugeForward()
    {
        var key = BridgeListenerStats.LastReceive("l");
        var later = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        await using (var ctx = _fixture.CreateContext())
        {
            await BridgeListenerStats.MarkAsync(ctx, key, later, CT);
        }

        await using (var ctx = _fixture.CreateContext())
        {
            await BridgeListenerStats.MarkAsync(ctx, key, later.AddMinutes(-5), CT);
        }

        var stored = await _fixture.CreateContext().Set<Statistic>().AsNoTracking().SingleAsync(x => x.Key == key, CT);
        BridgeListenerStats.ToTime(stored.Value).ShouldBe(later);
    }

    private static string AllText(ErrorOccurrence occurrence) =>
        string.Join('\n', occurrence.ExceptionType, occurrence.Message, occurrence.Stack, occurrence.Culprit);

    private static Dictionary<string, JsonElement> Metadata(Job job)
    {
        job.Metadata.ShouldNotBeNull();

        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(job.Metadata)!;
    }

    private string AddPurchase(string orderId, Dictionary<string, string>? extraAttributes = null, string? traceParent = null, DateTime? sentAt = null)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal) { ["Type"] = "PurchaseEvent" };
        foreach (var (name, value) in extraAttributes ?? [])
        {
            attributes[name] = value;
        }

        // camelCase, as a non-.NET sender would write it.
        return _broker.Add(Address, $"{{\"orderId\":\"{orderId}\",\"amount\":12.5}}", attributes, traceParent, sentAt);
    }

    private BridgeListenerService<TestContext> CreateListener(Action<BridgeListenerOptions>? configure = null, Action<WarpConfiguration>? warp = null)
    {
        _provider = CreateServices(addListener: true, configure, warp);

        return _provider.GetServices<WarpBackgroundService>()
            .OfType<BridgeListenerService<TestContext>>()
            .Single();
    }

    // addListener: false is a dashboard-only process: AddWarp with a provider, no listener registered.
    private ServiceProvider CreateServices(bool addListener, Action<BridgeListenerOptions>? configure = null, Action<WarpConfiguration>? warp = null)
    {
        using var probe = _fixture.CreateContext();
        var connectionString = probe.Database.GetConnectionString()!;
        var isPostgres = probe.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(options =>
        {
            if (isPostgres)
            {
                options.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
            }
            else
            {
                options.UseSqlServer(connectionString);
            }
        });
        services.AddKeyedSingleton<IBridgeBroker>(InMemoryBridgeBroker.Kind, _broker);
        services.AddWarp<TestContext>(opt =>
        {
            if (isPostgres)
            {
                opt.UsePostgreSql();
            }
            else
            {
                opt.UseSqlServer();
            }

            warp?.Invoke(opt);
            var options = new BridgeListenerOptions(Address)
            {
                Queue = WarpQueue,
                Mapper = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent"),
            };
            configure?.Invoke(options);
            if (addListener)
            {
                opt.AddBridgeListener(InMemoryBridgeBroker.Kind, options);
            }
        });

        return services.BuildServiceProvider(validateScopes: true);
    }

    // A mapper that breaks its contract and throws, with the body in the exception's message.
    private sealed class ThrowingMapper : IBridgeMessageMapper
    {
        public BridgeMapResult Map(BridgeInboundMessage message) => throw new FormatException($"cannot read {message.Body}");
    }

    // An envelope mapper stand-in: unwraps nothing, but reports a via and its own de-duplication key, as SNS does.
    private sealed class ViaMapper(IBridgeMessageMapper inner) : IBridgeMessageMapper
    {
        public BridgeMapResult Map(BridgeInboundMessage message) =>
            inner.Map(new BridgeInboundMessage(message.MessageId, message.Body, message.Attributes, "env-1", new BridgeVia("topic", "topic://t", "env-1")));
    }
}
