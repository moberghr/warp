using System.Diagnostics;
using System.Text.Json;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Bridge.Sqs;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Bridge.Sqs;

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
            config => config.UseSqsBridge(x => x.Send<SqsOutboundCommand>().ToQueue(queueUrl).TypeAttribute("MessageType", "OrderShipped")),
            services => services.AddSingleton<IAmazonSQS>(sqs));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new SqsOutboundCommand { OrderId = "o-42" });
        await publisher.SaveChangesAsync(CT);

        await server.WaitForJobState(jobId, State.Completed);

        var received = await sqs.ReceiveMessageAsync(
            new ReceiveMessageRequest { QueueUrl = queueUrl, WaitTimeSeconds = 1, MessageAttributeNames = ["All"] },
            CT);
        received.Messages.ShouldNotBeNull();
        var message = received.Messages.ShouldHaveSingleItem();
        JsonSerializer.Deserialize<SqsOutboundCommand>(message.Body)!.OrderId.ShouldBe("o-42");
        message.MessageAttributes["MessageType"].StringValue.ShouldBe("OrderShipped");
        message.MessageAttributes[SqsAttributeNames.WarpMessageId].StringValue.ShouldBe(jobId.ToString());
        var job = await server.GetJob(jobId);
        ActivityContext.TryParse(message.MessageAttributes[SqsAttributeNames.TraceParent].StringValue, null, out var trace).ShouldBeTrue();
        new Guid(trace.TraceId.ToHexString()).ShouldBe(job.TraceId!.Value);
        var metadata = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(job.Metadata!)!;
        metadata[SqsMetadataKeys.TargetQueueUrl].GetString().ShouldBe(queueUrl);
        metadata[SqsMetadataKeys.SentMessageId].GetString().ShouldBe(message.MessageId);
    }
}
