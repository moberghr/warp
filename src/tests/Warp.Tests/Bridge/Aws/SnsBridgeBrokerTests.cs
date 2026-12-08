using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Moq;
using Shouldly;
using Warp.Bridge.Aws;
using Warp.Core.Bridging;

namespace Warp.Tests.Bridge.Aws;

// The SNS side of the broker seam, against a stubbed IAmazonSimpleNotificationService: send only.
[Trait("Category", "NoDb")]
public class SnsBridgeBrokerTests
{
    private const string TopicArn = "arn:aws:sns:eu-west-1:000000000000:order-events";

    private readonly Mock<IAmazonSimpleNotificationService> _sns = new();

    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task SendAsync_Message_PublishesTheBodyWithStringAttributesAndReturnsTheMessageId()
    {
        PublishRequest? request = null;
        _sns.Setup(x => x.PublishAsync(It.IsAny<PublishRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PublishRequest, CancellationToken>((r, _) => request = r)
            .ReturnsAsync(new PublishResponse { MessageId = "sns-1" });

        var result = await new SnsBridgeBroker(_sns.Object).SendAsync(
            TopicArn,
            new BridgeOutgoingMessage
            {
                Body = "{\"OrderId\":\"o-1\"}",
                Attributes = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Type"] = "OrderPaid",
                    [BridgeAttributeNames.WarpMessageId] = "job-1",
                    [BridgeAttributeNames.TraceParent] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
                },
            },
            CT);

        result.MessageId.ShouldBe("sns-1");
        request.ShouldNotBeNull();
        request.TopicArn.ShouldBe(TopicArn);
        request.Message.ShouldBe("{\"OrderId\":\"o-1\"}");
        request.MessageAttributes.Keys.ShouldBe(["Type", BridgeAttributeNames.WarpMessageId, BridgeAttributeNames.TraceParent], ignoreOrder: true);
        request.MessageAttributes.Values.ShouldAllBe(x => x.DataType == "String");
        request.MessageAttributes["Type"].StringValue.ShouldBe("OrderPaid");
    }

    [TimedFact]
    public void Describe_TopicArn_IsNamedByItsLastSegment()
    {
        new SnsBridgeBroker(_sns.Object).Describe(TopicArn).ShouldBe(new BridgeEndpoint("sns", TopicArn, "order-events"));
    }

    [TimedFact]
    public async Task ReceiveAsync_Topic_IsNotSupported()
    {
        var broker = new SnsBridgeBroker(_sns.Object);

        broker.CanReceive.ShouldBeFalse();
        var ex = await Should.ThrowAsync<NotSupportedException>(() => broker.ReceiveAsync(TopicArn, 10, CT));
        ex.Message.ShouldContain(TopicArn);
        await Should.ThrowAsync<NotSupportedException>(() => broker.AcknowledgeAsync(TopicArn, [], CT));
    }

    [TimedFact]
    public void IsTopicArn_TellsATopicArnFromAQueueUrlAndOtherArns()
    {
        SnsBridgeBroker.IsTopicArn(TopicArn).ShouldBeTrue();
        SnsBridgeBroker.IsTopicArn("https://sqs.eu-west-1.amazonaws.com/000000000000/orders").ShouldBeFalse();
        SnsBridgeBroker.IsTopicArn("arn:aws:sqs:eu-west-1:000000000000:orders").ShouldBeFalse();
    }
}
