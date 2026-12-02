using Shouldly;
using Warp.Bridge.Sqs;

namespace Warp.Tests.Bridge.Sqs;

[Trait("Category", "NoDb")]
public class SqsInboxIdTests
{
    [TimedFact]
    public void Create_SameQueueAndKey_GivesTheSameVersion5Id()
    {
        var first = SqsInboxId.Create("https://sqs/q", "m-1");

        var second = SqsInboxId.Create("https://sqs/q", "m-1");

        second.ShouldBe(first);
        first.Version.ShouldBe(5);
        (first.Variant & 0b1100).ShouldBe(0b1000);
    }

    [TimedFact]
    public void Create_OtherQueue_GivesAnotherId()
    {
        SqsInboxId.Create("https://sqs/a", "m-1").ShouldNotBe(SqsInboxId.Create("https://sqs/b", "m-1"));
    }

    [TimedFact]
    public void Create_KnownInput_MatchesAnIndependentUuid5()
    {
        // Pins the algorithm: a change would re-key every inbox row and let in-flight redeliveries through.
        // Reference: Python's uuid.uuid5(UUID("6f0d6c7e-3f5b-4d55-9a0e-8f3c3b0b6a41"), "q\nk").
        var id = SqsInboxId.Create("q", "k");

        id.ShouldBe(new Guid("120a2388-3c36-578d-98f8-52a5b5c3fa62"));
    }
}
