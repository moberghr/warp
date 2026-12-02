using System.Text.Json;
using Shouldly;
using Warp.Bridge.Sqs;

namespace Warp.Tests.Bridge.Sqs;

[Trait("Category", "NoDb")]
public class SqsMapperTests
{
    private static readonly SqsTypeAttributeMapper Mapper = SqsMappers.TypeAttribute().Map<SqsPurchaseEvent>("PurchaseEvent");

    [TimedFact]
    public void TypeAttribute_KnownType_Maps()
    {
        var result = Mapper.Map(Message("{\"orderId\":\"o-1\"}", ("Type", "PurchaseEvent")));

        result.IsMapped.ShouldBeTrue();
        result.TypeName.ShouldBe("PurchaseEvent");
    }

    [TimedFact]
    public void TypeAttribute_NoAttribute_IsUnmapped()
    {
        var result = Mapper.Map(Message("{}"));

        result.IsMapped.ShouldBeFalse();
        result.Failure.ShouldBe("no 'Type' attribute");
    }

    [TimedFact]
    public void TypeAttribute_UnknownType_IsUnmapped()
    {
        var result = Mapper.Map(Message("{}", ("Type", "Other")));

        result.Failure.ShouldBe("unknown type 'Other'");
    }

    [TimedFact]
    public void TypeAttribute_BodyNotJson_IsUnmappedWithoutQuotingTheBody()
    {
        var result = Mapper.Map(Message("card 4111111111111111", ("Type", "PurchaseEvent")));

        result.IsMapped.ShouldBeFalse();
        result.Failure.ShouldNotBeNull();
        result.Failure.ShouldNotContain("4111");
    }

    [TimedFact]
    public void TypeAttribute_SameTypeNameTwice_Throws()
    {
        var mapper = SqsMappers.TypeAttribute().Map<SqsPurchaseEvent>("A");

        Should.Throw<InvalidOperationException>(() => mapper.Map<SqsOutboundCommand>("A"));
    }

    [TimedFact]
    public void Sns_NotificationEnvelope_UnwrapsBodyAttributesAndMessageId()
    {
        var envelope = JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = "sns-1",
            Message = "{\"orderId\":\"o-1\"}",
            MessageAttributes = new { Type = new { Type = "String", Value = "PurchaseEvent" } },
        });
        SqsInboundMessage? seen = null;
        var mapper = SqsMappers.Sns(new CapturingMapper(x => seen = x));

        mapper.Map(Message(envelope, ("outer", "kept")));

        seen.ShouldNotBeNull();
        seen.Body.ShouldBe("{\"orderId\":\"o-1\"}");
        seen.DeduplicationKey.ShouldBe("sns-1");
        seen.Attributes["Type"].ShouldBe("PurchaseEvent");
        seen.Attributes["outer"].ShouldBe("kept");
    }

    [TimedFact]
    public void Sns_RawBody_IsUnmapped()
    {
        var result = SqsMappers.Sns(Mapper).Map(Message("{\"orderId\":\"o-1\"}", ("Type", "PurchaseEvent")));

        result.Failure.ShouldBe("body is not an SNS notification envelope");
    }

    private static SqsInboundMessage Message(string body, params (string Name, string Value)[] attributes) =>
        new("m-1", body, attributes.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal));

    private sealed class CapturingMapper(Action<SqsInboundMessage> capture) : ISqsMessageMapper
    {
        public SqsMapResult Map(SqsInboundMessage message)
        {
            capture(message);

            return SqsMapResult.Unmapped("captured");
        }
    }
}
