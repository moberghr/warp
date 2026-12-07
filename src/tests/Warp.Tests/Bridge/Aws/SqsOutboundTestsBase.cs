using System.Diagnostics;
using System.Text.Json;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Bridge.Aws;
using Warp.Core.Bridging;
using Warp.Core.Enums;
using Warp.Core.Helper;
using Warp.Tests.Bridging;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Bridge.Aws;

// The outbound send end to end: a job enqueued through the outbox, run by a real server, lands in an emulator queue.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
[Trait("Category", "Sqs")]
public abstract class SqsOutboundTestsBase : IntegrationTestBase
{
    protected SqsOutboundTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task Send_EnqueuedJob_ReachesTheQueueWithWarpAttributes()
    {
        using var sqs = await SharedFlociContainer.CreateSqsClientAsync(CT);
        var (queueUrl, _) = await SharedFlociContainer.CreateQueueAsync(sqs, "out", ct: CT);
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            config => config.UseAwsBridge(x => x.Send<BridgeOutboundCommand>().ToQueue(queueUrl).TypeAttribute("MessageType", "OrderShipped")),
            services => services.AddSingleton<IAmazonSQS>(sqs));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BridgeOutboundCommand { OrderId = "o-42" }, new JobParameters { Metadata = new() { ["tenant"] = "t1" } });
        await publisher.SaveChangesAsync(CT);

        await server.WaitForJobState(jobId, State.Completed);

        var received = await sqs.ReceiveMessageAsync(
            new ReceiveMessageRequest { QueueUrl = queueUrl, WaitTimeSeconds = 1, MessageAttributeNames = ["All"] },
            CT);
        received.Messages.ShouldNotBeNull();
        var message = received.Messages.ShouldHaveSingleItem();
        JsonSerializer.Deserialize<BridgeOutboundCommand>(message.Body)!.OrderId.ShouldBe("o-42");
        message.MessageAttributes["MessageType"].StringValue.ShouldBe("OrderShipped");
        message.MessageAttributes[BridgeAttributeNames.WarpMessageId].StringValue.ShouldBe(jobId.ToString());
        message.MessageAttributes[BridgeAttributeNames.WarpMetadata].StringValue.ShouldContain("\"tenant\":\"t1\"");
        var job = await server.GetJob(jobId);
        ActivityContext.TryParse(message.MessageAttributes[BridgeAttributeNames.TraceParent].StringValue, null, out var trace).ShouldBeTrue();
        new Guid(trace.TraceId.ToHexString()).ShouldBe(job.TraceId!.Value);
        var metadata = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(job.Metadata!)!;
        metadata[BridgeMetadataKeys.TargetAddress].GetString().ShouldBe(queueUrl);
        metadata[BridgeMetadataKeys.TargetMessageId].GetString().ShouldBe(message.MessageId);
    }
}
