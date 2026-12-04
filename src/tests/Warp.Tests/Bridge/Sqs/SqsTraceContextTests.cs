using Shouldly;
using Warp.Bridge.Sqs;

namespace Warp.Tests.Bridge.Sqs;

[Trait("Category", "NoDb")]
public class SqsTraceContextTests
{
    [TimedFact]
    public void AwsTraceHeaderToTraceParent_XRayHeader_GivesTheW3CTraceParent()
    {
        var traceParent = SqsTraceContext.AwsTraceHeaderToTraceParent("Root=1-5759e988-bd862e3fe1be46a994272793;Parent=53995c3f42cd8ad8;Sampled=1");

        traceParent.ShouldBe("00-5759e988bd862e3fe1be46a994272793-53995c3f42cd8ad8-01");
    }

    [TimedTheory]
    [InlineData("")]
    [InlineData("Root=1-5759e988-bd86;Parent=53995c3f42cd8ad8")]
    [InlineData("Root=1-5759e988-bd862e3fe1be46a994272793")]
    public void AwsTraceHeaderToTraceParent_Malformed_GivesNull(string header)
    {
        SqsTraceContext.AwsTraceHeaderToTraceParent(header).ShouldBeNull();
    }
}
