using System.Diagnostics;
using System.Text.Json;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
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

// The topic send end to end: a job enqueued through the outbox, run by a real server, published to an emulator topic
// and delivered to the queue subscribed to it, in SNS's envelope (raw delivery off) with Warp's attributes.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
[Trait("Category", "Sqs")]
public abstract class SnsOutboundTestsBase : IntegrationTestBase
{
    protected SnsOutboundTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task SendToTopic_EnqueuedJob_ReachesTheSubscribedQueueWithWarpAttributesInTheEnvelope()
    {
        using var sqs = await SharedFlociContainer.CreateSqsClientAsync(CT);
        using var sns = await SharedFlociContainer.CreateSnsClientAsync(CT);
        var topic = await sns.CreateTopicAsync($"out-{Guid.NewGuid():N}", CT);
        var (queueUrl, queueArn) = await SharedFlociContainer.CreateQueueAsync(sqs, "sub", ct: CT);
        await sns.SubscribeAsync(new SubscribeRequest { TopicArn = topic.TopicArn, Protocol = "sqs", Endpoint = queueArn }, CT);
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            config => config.UseAwsBridge(x => x.Send<BridgeOutboundCommand>().ToTopic(topic.TopicArn).TypeAttribute("MessageType", "OrderShipped")),
            services => services.AddSingleton<IAmazonSimpleNotificationService>(sns));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BridgeOutboundCommand { OrderId = "o-42" }, new JobParameters { Metadata = new() { ["tenant"] = "t1" } });
        await publisher.SaveChangesAsync(CT);

        await server.WaitForJobState(jobId, State.Completed);

        var received = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = queueUrl, WaitTimeSeconds = 1 }, CT);
        received.Messages.ShouldNotBeNull();
        using var envelope = JsonDocument.Parse(received.Messages.ShouldHaveSingleItem().Body);
        var root = envelope.RootElement;
        root.GetProperty("TopicArn").GetString().ShouldBe(topic.TopicArn);
        JsonSerializer.Deserialize<BridgeOutboundCommand>(root.GetProperty("Message").GetString()!)!.OrderId.ShouldBe("o-42");
        var attributes = root.GetProperty("MessageAttributes");
        attributes.GetProperty("MessageType").GetProperty("Value").GetString().ShouldBe("OrderShipped");
        attributes.GetProperty(BridgeAttributeNames.WarpMessageId).GetProperty("Value").GetString().ShouldBe(jobId.ToString());
        attributes.GetProperty(BridgeAttributeNames.WarpMetadata).GetProperty("Value").GetString()!.ShouldContain("\"tenant\":\"t1\"");
        var job = await server.GetJob(jobId);
        ActivityContext.TryParse(attributes.GetProperty(BridgeAttributeNames.TraceParent).GetProperty("Value").GetString(), null, out var trace).ShouldBeTrue();
        new Guid(trace.TraceId.ToHexString()).ShouldBe(job.TraceId!.Value);
        var metadata = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(job.Metadata!)!;
        metadata[BridgeMetadataKeys.TargetKind].GetString().ShouldBe("sns");
        metadata[BridgeMetadataKeys.TargetAddress].GetString().ShouldBe(topic.TopicArn);
        metadata[BridgeMetadataKeys.TargetMessageId].GetString().ShouldBe(root.GetProperty("MessageId").GetString());
    }
}
