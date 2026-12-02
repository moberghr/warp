using Shouldly;
using Warp.Bridge.Sqs;

namespace Warp.Tests.Bridge.Sqs;

[Trait("Category", "NoDb")]
public class SqsTraceContextTests
{
    [TimedFact]
    public void ParseAwsTraceHeader_XRayHeader_GivesTheW3CContext()
    {
        var context = SqsTraceContext.ParseAwsTraceHeader("Root=1-5759e988-bd862e3fe1be46a994272793;Parent=53995c3f42cd8ad8;Sampled=1");

        context.ShouldNotBeNull();
        context.Value.TraceId.ToHexString().ShouldBe("5759e988bd862e3fe1be46a994272793");
        context.Value.SpanId.ToHexString().ShouldBe("53995c3f42cd8ad8");
    }

    [TimedTheory]
    [InlineData("")]
    [InlineData("Root=1-5759e988-bd86;Parent=53995c3f42cd8ad8")]
    [InlineData("Root=1-5759e988-bd862e3fe1be46a994272793")]
    public void ParseAwsTraceHeader_Malformed_GivesNull(string header)
    {
        SqsTraceContext.ParseAwsTraceHeader(header).ShouldBeNull();
    }
}
