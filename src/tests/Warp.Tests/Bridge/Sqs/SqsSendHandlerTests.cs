using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Warp.Bridge.Sqs;
using Warp.Core.Handlers;

namespace Warp.Tests.Bridge.Sqs;

[Trait("Category", "NoDb")]
public class SqsSendHandlerTests
{
    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task HandleAsync_SendFails_ThrowsSoWarpRetries()
    {
        var sqs = new Mock<IAmazonSQS>();
        sqs.Setup(x => x.SendMessageAsync(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonSQSException("Rate exceeded") { ErrorCode = "ThrottlingException" });
        var handler = new SqsSendHandler<SqsOutboundCommand>(sqs.Object, new SqsSendTarget<SqsOutboundCommand> { QueueUrl = "https://q" }, new JobContext { JobId = Guid.NewGuid() });

        await Should.ThrowAsync<AmazonSQSException>(() => handler.HandleAsync(new SqsOutboundCommand(), CT));
    }

    [TimedFact]
    public async Task HandleAsync_NoActivity_SendsJobIdTypeAndTraceAndRecordsTheTarget()
    {
        SendMessageRequest? sent = null;
        var sqs = new Mock<IAmazonSQS>();
        sqs.Setup(x => x.SendMessageAsync(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .Callback<SendMessageRequest, CancellationToken>((request, _) => sent = request)
            .ReturnsAsync(new SendMessageResponse { MessageId = "sqs-1" });
        var jobId = Guid.NewGuid();
        var traceId = Guid.NewGuid();
        var jobContext = new JobContext { JobId = jobId, TraceId = traceId };
        var handler = new SqsSendHandler<SqsOutboundCommand>(sqs.Object, new SqsSendTarget<SqsOutboundCommand> { QueueUrl = "https://q" }, jobContext);

        await handler.HandleAsync(new SqsOutboundCommand { OrderId = "o-1" }, CT);

        sent.ShouldNotBeNull();
        sent.QueueUrl.ShouldBe("https://q");
        sent.MessageAttributes["Type"].StringValue.ShouldBe(nameof(SqsOutboundCommand));
        sent.MessageAttributes[SqsAttributeNames.WarpMessageId].StringValue.ShouldBe(jobId.ToString());
        sent.MessageAttributes[SqsAttributeNames.TraceParent].StringValue.ShouldStartWith($"00-{traceId:N}-");
        jobContext.Metadata[SqsMetadataKeys.TargetQueueUrl].ShouldBe("https://q");
        jobContext.Metadata[SqsMetadataKeys.SentMessageId].ShouldBe("sqs-1");
    }

    [TimedFact]
    public void Check_SentTypeWithALocalHandler_Throws()
    {
        var services = new ServiceCollection();
        services.AddTransient<IJobHandler<SqsOutboundCommand>, SqsSendHandler<SqsOutboundCommand>>();

        // A factory, not a handler class: the mediator generator would register a class for every test host.
        services.AddTransient<IJobHandler<SqsOutboundCommand>>(_ => throw new InvalidOperationException("never resolved"));
        var registration = new SqsSendRegistration(typeof(SqsOutboundCommand), typeof(IJobHandler<SqsOutboundCommand>), typeof(SqsSendHandler<SqsOutboundCommand>));

        var ex = Should.Throw<InvalidOperationException>(() => SqsBridgeStartupCheck.Check(services, [registration]));

        ex.Message.ShouldContain(nameof(SqsOutboundCommand));
    }
}
