using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Warp.Core;
using Warp.Core.Bridging;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Events;
using Warp.Core.Notifications;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Bridging;

// The listener inside a real server: it stages on the server's own context (§2.14), so a mapper that publishes an
// IMessage gets a Message row the MessageRouter routes like any other.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class BridgeListenerServerTestsBase : IntegrationTestBase
{
    private const string Address = "memory://in";

    protected BridgeListenerServerTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task PollOnceAsync_MapperPublishesAMessage_StagesItOnTheServerContextWakesTheRouterAfterTheCommitAndItsHandlerRuns()
    {
        var broker = new InMemoryBridgeBroker();
        broker.Add(Address, "{}", new() { ["Type"] = nameof(SingleHandlerMessage) });
        await using var server = await WarpTestServer.StartAsync(Fixture, configure: null, configureServices: null);
        var listener = new BridgeListenerService<TestContext>(
            new BridgeListenerOptions(Address) { Mapper = new MessageMapper() },
            broker,
            server.GetService<IServiceScopeFactory>(),
            server.GetService<IErrorOccurrenceRecorder>(),
            TimeProvider.System,
            new WarpConfiguration(),
            server.GetService<ServerTaskSignals<TestContext>>(),
            server.GetService<IWarpNotificationTransport>(),
            NullLogger<BridgeListenerService<TestContext>>.Instance);

        // At the wake, the Message row must already be committed: a wake before the commit would find nothing to route.
        var committedAtWake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = server.GetService<ServerTaskSignals<TestContext>>().Subscribe(ServerTaskSignal.MessageEnqueued, () =>
        {
            using var ctx = Fixture.CreateContext();
            committedAtWake.TrySetResult(ctx.Set<Job>().Any(x => x.Kind == JobKind.Message));
        });

        var outcome = await listener.PollOnceAsync(CT);

        outcome.Created.ShouldBe(1);
        (await committedAtWake.Task.WaitAsync(TimeSpan.FromSeconds(5), CT)).ShouldBeTrue("the router is woken after the commit");
        var message = await Fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(x => x.Kind == JobKind.Message, CT);
        message.Type.ShouldBe(typeof(SingleHandlerMessage).AssemblyQualifiedName);
        message.Metadata.ShouldNotBeNull().ShouldContain($"\"{BridgeMetadataKeys.SourceKind}\":\"{InMemoryBridgeBroker.Kind}\"", Case.Sensitive, "a published message carries the listener's metadata, like an enqueued job");
        (await Fixture.CreateContext().Set<ReceivedMessage>().AsNoTracking().SingleAsync(CT)).JobId.ShouldBe(message.Id);

        await WarpTestServer.WaitUntil(
            async () => await Fixture.CreateContext().Set<Job>().AnyAsync(x => x.ParentJobId == message.Id && x.CurrentState == State.Completed, CT),
            TimeSpan.FromSeconds(8));
        server.GetService<MultiHandlerCounter>().CountA.ShouldBe(1);
    }

    [TimedFact]
    public async Task PollOnceAsync_MappedJob_WakesTheWorkersOfItsQueueAfterTheCommit()
    {
        var broker = new InMemoryBridgeBroker();
        broker.Add(Address, "{\"orderId\":\"o-1\"}", new() { ["Type"] = "PurchaseEvent" });
        await using var server = await WarpTestServer.StartAsync(Fixture, configure: null, configureServices: null);
        var listener = new BridgeListenerService<TestContext>(
            new BridgeListenerOptions(Address) { Queue = "bridge-wake", Mapper = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent") },
            broker,
            server.GetService<IServiceScopeFactory>(),
            server.GetService<IErrorOccurrenceRecorder>(),
            TimeProvider.System,
            new WarpConfiguration(),
            server.GetService<ServerTaskSignals<TestContext>>(),
            server.GetService<IWarpNotificationTransport>(),
            NullLogger<BridgeListenerService<TestContext>>.Instance);
        var committedAtWake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = server.GetService<ServerTaskSignals<TestContext>>().SubscribeJobEnqueued(["bridge-wake"], () =>
        {
            using var ctx = Fixture.CreateContext();
            committedAtWake.TrySetResult(ctx.Set<Job>().Any(x => x.Queue == "bridge-wake"));
        });

        (await listener.PollOnceAsync(CT)).Created.ShouldBe(1);

        (await committedAtWake.Task.WaitAsync(TimeSpan.FromSeconds(5), CT)).ShouldBeTrue("the queue's workers are woken after the commit");
    }

    [TimedFact]
    public async Task HostedListener_MessageOnTheBroker_BecomesAJobTheServerRuns()
    {
        // The listener as a server hosts it (background-service host, lease, its own loop), not driven by hand.
        var broker = new InMemoryBridgeBroker { LongPoll = true };
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: cfg => cfg.AddBridgeListener(InMemoryBridgeBroker.Kind, new BridgeListenerOptions(Address) { Name = "memory:hosted", Mapper = new MessageMapper() }),
            configureServices: services => services.AddKeyedSingleton<IBridgeBroker>(InMemoryBridgeBroker.Kind, broker));

        broker.Add(Address, "{}", new() { ["Type"] = nameof(SingleHandlerMessage) });

        await WarpTestServer.WaitUntil(
            "the received message's routed job to complete",
            async () => await Fixture.CreateContext().Set<Job>().AnyAsync(x => x.ParentJobId != null && x.CurrentState == State.Completed, CT),
            TimeSpan.FromSeconds(8),
            CT);
        server.GetService<MultiHandlerCounter>().CountA.ShouldBe(1);
        (await Fixture.CreateContext().Set<ReceivedMessage>().CountAsync(CT)).ShouldBe(1);
    }

    // A mapper whose job is a message: its Enqueue delegate publishes it, as a host's custom mapper may.
    private sealed class MessageMapper : IBridgeMessageMapper
    {
        public BridgeMapResult Map(BridgeInboundMessage message) =>
            BridgeMapResult.Mapped(message, nameof(SingleHandlerMessage), (publisher, parameters) => publisher.Publish(new SingleHandlerMessage(), parameters.Queue));
    }
}
