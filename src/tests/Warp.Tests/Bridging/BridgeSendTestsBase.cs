using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.Bridging;
using Warp.Core.Enums;
using Warp.Core.Helper;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Bridging;

// The bridge send end to end: a job enqueued through the outbox, run by a real server, handed to the broker.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class BridgeSendTestsBase : IntegrationTestBase
{
    private const string Address = "memory://out";

    protected BridgeSendTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task AddBridgeSend_EnqueuedJob_IsSentWithWarpAttributesAndRecordsTheTarget()
    {
        var broker = new InMemoryBridgeBroker();
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            config => config.AddBridgeSend<BridgeOutboundCommand>(InMemoryBridgeBroker.Kind, Address, x => x.TypeAttributeValue = "OrderShipped"),
            services => services.AddKeyedSingleton<IBridgeBroker>(InMemoryBridgeBroker.Kind, broker));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BridgeOutboundCommand { OrderId = "o-42" });
        await publisher.SaveChangesAsync(CT);

        await server.WaitForJobState(jobId, State.Completed);

        var (address, message) = broker.Sent.ShouldHaveSingleItem();
        address.ShouldBe(Address);
        JsonSerializer.Deserialize<BridgeOutboundCommand>(message.Body)!.OrderId.ShouldBe("o-42");
        message.Attributes["Type"].ShouldBe("OrderShipped");
        message.Attributes[BridgeAttributeNames.WarpMessageId].ShouldBe(jobId.ToString());
        var job = await server.GetJob(jobId);
        ActivityContext.TryParse(message.Attributes[BridgeAttributeNames.TraceParent], null, out var trace).ShouldBeTrue();
        new Guid(trace.TraceId.ToHexString()).ShouldBe(job.TraceId!.Value);
        var metadata = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(job.Metadata!)!;
        metadata[BridgeMetadataKeys.TargetKind].GetString().ShouldBe(InMemoryBridgeBroker.Kind);
        metadata[BridgeMetadataKeys.TargetAddress].GetString().ShouldBe(Address);
        metadata[BridgeMetadataKeys.TargetMessageId].GetString().ShouldBe("sent-1");
    }

    [TimedFact]
    public async Task AddBridgeSendAll_EnqueuedJobOfAMatchedType_IsSentWithItsDefaultName()
    {
        var broker = new InMemoryBridgeBroker();
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            config => config.AddBridgeSendAll<IBridgeTestEvent>(InMemoryBridgeBroker.Kind, Address),
            services => services.AddKeyedSingleton<IBridgeBroker>(InMemoryBridgeBroker.Kind, broker));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BridgeRefundEvent { OrderId = "o-7" });
        await publisher.SaveChangesAsync(CT);

        await server.WaitForJobState(jobId, State.Completed);

        var (address, message) = broker.Sent.ShouldHaveSingleItem();
        address.ShouldBe(Address);
        JsonSerializer.Deserialize<BridgeRefundEvent>(message.Body)!.OrderId.ShouldBe("o-7");
        message.Attributes["Type"].ShouldBe(nameof(BridgeRefundEvent));
        message.Attributes[BridgeAttributeNames.WarpMessageId].ShouldBe(jobId.ToString());
    }

    [TimedFact]
    public async Task AddBridgeSend_JobWithHostMetadata_SendsItInOneAttributeWithoutWarpsKeys()
    {
        var broker = new InMemoryBridgeBroker();
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            config => config.AddBridgeSend<BridgeOutboundCommand>(InMemoryBridgeBroker.Kind, Address),
            services => services.AddKeyedSingleton<IBridgeBroker>(InMemoryBridgeBroker.Kind, broker));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BridgeOutboundCommand { OrderId = "o-42" }, new JobParameters { Metadata = new() { ["tenant"] = "t1", ["MaxRetries"] = 2 } });
        await publisher.SaveChangesAsync(CT);

        await server.WaitForJobState(jobId, State.Completed);

        var (_, message) = broker.Sent.ShouldHaveSingleItem();
        var carried = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(message.Attributes[BridgeAttributeNames.WarpMetadata])!;
        carried["tenant"].GetString().ShouldBe("t1");
        carried.Keys.ShouldNotContain("MaxRetries");
        carried.Keys.ShouldNotContain(x => x.StartsWith("Warp", StringComparison.Ordinal));
    }

    [TimedFact]
    public async Task AddBridgeSend_CarryMetadataOff_SendsNoMetadataAttribute()
    {
        var broker = new InMemoryBridgeBroker();
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            config => config.AddBridgeSend<BridgeOutboundCommand>(InMemoryBridgeBroker.Kind, Address, x => x.CarryMetadata = false),
            services => services.AddKeyedSingleton<IBridgeBroker>(InMemoryBridgeBroker.Kind, broker));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BridgeOutboundCommand { OrderId = "o-42" }, new JobParameters { Metadata = new() { ["tenant"] = "t1" } });
        await publisher.SaveChangesAsync(CT);

        await server.WaitForJobState(jobId, State.Completed);

        broker.Sent.ShouldHaveSingleItem().Message.Attributes.ContainsKey(BridgeAttributeNames.WarpMetadata).ShouldBeFalse();
    }
}
