using System.Text.Json;
using Shouldly;
using Warp.Bridge.Aws;
using Warp.Core.Bridging;
using Warp.Tests.Bridging;

namespace Warp.Tests.Bridge.Aws;

[Trait("Category", "NoDb")]
public class SqsMapperTests
{
    [TimedFact]
    public void Sns_NotificationEnvelope_UnwrapsBodyAttributesMessageIdAndTopic()
    {
        var envelope = JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = "sns-1",
            TopicArn = "arn:aws:sns:us-east-1:000000000000:t",
            Message = "{\"orderId\":\"o-1\"}",
            MessageAttributes = new { Type = new { Type = "String", Value = "PurchaseEvent" } },
        });
        BridgeInboundMessage? seen = null;
        var mapper = SqsMappers.Sns(new CapturingMapper(x => seen = x));

        mapper.Map(Message(envelope, ("outer", "kept")));

        seen.ShouldNotBeNull();
        seen.Body.ShouldBe("{\"orderId\":\"o-1\"}");
        seen.DeduplicationKey.ShouldBe("sns-1");
        seen.Via.ShouldBe(new BridgeVia("sns", "arn:aws:sns:us-east-1:000000000000:t", "sns-1"));
        seen.Attributes["Type"].ShouldBe("PurchaseEvent");
        seen.Attributes["outer"].ShouldBe("kept");
    }

    [TimedFact]
    public void Sns_RawBody_IsUnmapped()
    {
        var inner = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent");

        var result = SqsMappers.Sns(inner).Map(Message("{\"orderId\":\"o-1\"}", ("Type", "PurchaseEvent")));

        result.Failure.ShouldBe("body is not an SNS notification envelope");
    }

    [TimedTheory]
    [InlineData("{\"Type\":1,\"MessageId\":\"sns-1\",\"Message\":\"{}\"}")]
    [InlineData("{\"Type\":{\"x\":1},\"MessageId\":\"sns-1\",\"Message\":\"{}\"}")]
    [InlineData("{\"Type\":[\"Notification\"],\"MessageId\":\"sns-1\",\"Message\":\"{}\"}")]
    public void Sns_TypeThatIsNotAString_IsUnmappedWithoutThrowing(string body)
    {
        var inner = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent");

        var result = SqsMappers.Sns(inner).Map(Message(body));

        result.Failure.ShouldBe("body is not an SNS notification envelope");
    }

    [TimedTheory]
    [InlineData("not json", "body is not an SNS envelope (not JSON)")]
    [InlineData("{\"Type\":\"SubscriptionConfirmation\",\"MessageId\":\"sns-1\",\"Message\":\"{}\"}", "body is not an SNS notification envelope")]
    [InlineData("{\"Type\":\"Notification\",\"MessageId\":\"sns-1\"}", "body is not an SNS notification envelope")]
    [InlineData("{\"Type\":\"Notification\",\"Message\":\"{}\"}", "body is not an SNS notification envelope")]
    public void Sns_NotANotificationEnvelope_IsUnmappedWithItsReason(string body, string reason)
    {
        var inner = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent");

        SqsMappers.Sns(inner).Map(Message(body)).Failure.ShouldBe(reason);
    }

    [TimedFact]
    public void Sns_AttributeOnBothTheQueueMessageAndTheEnvelope_TheEnvelopesWins()
    {
        var envelope = JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = "sns-1",
            Message = "{}",
            MessageAttributes = new { Type = new { Type = "String", Value = "FromTheEnvelope" } },
        });
        BridgeInboundMessage? seen = null;

        SqsMappers.Sns(new CapturingMapper(x => seen = x)).Map(Message(envelope, ("Type", "FromTheQueue")));

        seen.ShouldNotBeNull().Attributes["Type"].ShouldBe("FromTheEnvelope");
    }

    private static BridgeInboundMessage Message(string body, params (string Name, string Value)[] attributes) =>
        new("m-1", body, attributes.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal));

    private sealed class CapturingMapper(Action<BridgeInboundMessage> capture) : IBridgeMessageMapper
    {
        public BridgeMapResult Map(BridgeInboundMessage message)
        {
            capture(message);

            return BridgeMapResult.Unmapped("captured");
        }
    }
}
