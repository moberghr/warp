using Shouldly;
using Warp.Core.Bridging;

namespace Warp.Tests.Bridging;

[Trait("Category", "NoDb")]
public class BridgeJobFactsTests
{
    private static readonly DateTime Created = new(2026, 12, 1, 10, 0, 5, DateTimeKind.Utc);

    [TimedFact]
    public void ReadSource_FullFacts_ReadsEveryFieldAndTheWait()
    {
        var sender = Guid.NewGuid();
        var metadata = new Dictionary<string, object>
        {
            [BridgeMetadataKeys.SourceKind] = "sqs",
            [BridgeMetadataKeys.SourceAddress] = "https://queue.example/000000000000/orders",
            [BridgeMetadataKeys.SourceMessageId] = "m-1",
            [BridgeMetadataKeys.SourceSentAt] = "2026-12-01T10:00:02.0000000Z",
            [BridgeMetadataKeys.SourceAttempt] = 3L,
            [BridgeMetadataKeys.SourceSenderJobId] = sender.ToString(),
            [BridgeMetadataKeys.SourceViaKind] = "sns",
            [BridgeMetadataKeys.SourceViaAddress] = "arn:example:topic",
            [BridgeMetadataKeys.SourceViaMessageId] = "n-1",
        };

        var source = BridgeJobFacts.ReadSource(metadata, Created);

        source.ShouldNotBeNull();
        source.Kind.ShouldBe("sqs");
        source.Address.ShouldBe("https://queue.example/000000000000/orders");
        source.MessageId.ShouldBe("m-1");
        source.SentAt.ShouldBe(new DateTime(2026, 12, 1, 10, 0, 2, DateTimeKind.Utc));
        source.WaitMs.ShouldBe(3000);
        source.Attempt.ShouldBe(3);
        source.SenderJobId.ShouldBe(sender);
        source.ViaKind.ShouldBe("sns");
        source.ViaAddress.ShouldBe("arn:example:topic");
        source.ViaMessageId.ShouldBe("n-1");
    }

    [TimedFact]
    public void ReadSource_NoSourceKeys_IsNull()
    {
        BridgeJobFacts.ReadSource(new Dictionary<string, object> { ["MaxRetries"] = 3L }, Created).ShouldBeNull();
    }

    [TimedFact]
    public void ReadSource_MalformedOptionalValues_AreSkipped()
    {
        var metadata = new Dictionary<string, object>
        {
            [BridgeMetadataKeys.SourceKind] = "sqs",
            [BridgeMetadataKeys.SourceAddress] = "q",
            [BridgeMetadataKeys.SourceSentAt] = "yesterday",
            [BridgeMetadataKeys.SourceAttempt] = "many",
            [BridgeMetadataKeys.SourceSenderJobId] = "not-a-guid",
        };

        var source = BridgeJobFacts.ReadSource(metadata, Created);

        source.ShouldNotBeNull();
        source.SentAt.ShouldBeNull();
        source.WaitMs.ShouldBeNull();
        source.Attempt.ShouldBeNull();
        source.SenderJobId.ShouldBeNull();
    }

    [TimedFact]
    public void ReadSource_SentAfterCreation_WaitIsZero()
    {
        var metadata = new Dictionary<string, object>
        {
            [BridgeMetadataKeys.SourceKind] = "sqs",
            [BridgeMetadataKeys.SourceAddress] = "q",
            [BridgeMetadataKeys.SourceSentAt] = "2026-12-01T10:00:09.0000000Z",
        };

        BridgeJobFacts.ReadSource(metadata, Created)!.WaitMs.ShouldBe(0);
    }

    [TimedFact]
    public void ReadTarget_SentJob_ReadsTarget()
    {
        var metadata = new Dictionary<string, object>
        {
            [BridgeMetadataKeys.TargetKind] = "sqs",
            [BridgeMetadataKeys.TargetAddress] = "q",
            [BridgeMetadataKeys.TargetMessageId] = "m-9",
        };

        var target = BridgeJobFacts.ReadTarget(metadata);

        target.ShouldNotBeNull();
        target.Kind.ShouldBe("sqs");
        target.Address.ShouldBe("q");
        target.MessageId.ShouldBe("m-9");
    }
}
