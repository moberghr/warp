using Shouldly;
using Warp.Core.Bridging;
using Warp.Core.Handlers;

namespace Warp.Tests.Bridging;

// The warp-metadata attribute: only the host's keys cross, and typed values come back as the same types (§8.16).
[Trait("Category", "NoDb")]
public sealed class BridgeMetadataCarryTests
{
    [TimedTheory]
    [InlineData(BridgeMetadataKeys.SourceKind)]
    [InlineData(BridgeMetadataKeys.TargetAddress)]
    [InlineData("attr.Type")]
    [InlineData("MaxRetries")]
    [InlineData("RetriedTimes")]
    [InlineData("TimeoutDeadlineUtc")]
    [InlineData("TimeoutSeconds")]
    [InlineData("ConcurrencyKey")]
    [InlineData("RateLimitKey")]
    [InlineData("CanBeRestarted")]
    [InlineData(Warp.Core.Concurrency.RecoveryStamp.RecoveredAtKey)]
    [InlineData(Warp.Core.Concurrency.RecoveryStamp.WaitUntilKey)]
    public void IsWarpKey_WarpsOwnKeys_AreLeftOut(string key)
    {
        BridgeMetadataCarry.IsWarpKey(key).ShouldBeTrue();
    }

    [TimedTheory]
    [InlineData("tenant")]
    [InlineData("correlation-id")]
    [InlineData("warehouse")]
    public void IsWarpKey_HostKeys_Cross(string key)
    {
        BridgeMetadataCarry.IsWarpKey(key).ShouldBeFalse();
    }

    [TimedFact]
    public void Pack_OnlyWarpKeys_IsNull()
    {
        BridgeMetadataCarry.Pack(new Dictionary<string, object> { ["MaxRetries"] = 3L, [BridgeMetadataKeys.TargetKind] = "sqs" }).ShouldBeNull();
    }

    [TimedFact]
    public void PackThenUnpack_TypedValues_RoundTripThroughAJobsStoredMetadata()
    {
        var at = new DateTime(2026, 12, 4, 10, 30, 15, 123, DateTimeKind.Utc);

        // The sender's metadata as the worker reads it back from the job row.
        var sent = MetadataSerializer.Deserialize(MetadataSerializer.Serialize(new Dictionary<string, object>
        {
            ["tenant"] = "t1",
            ["count"] = 42,
            ["ratio"] = 0.5,
            ["priority"] = true,
            ["at"] = at,
            ["MaxRetries"] = 3,
        }));

        var restored = BridgeMetadataCarry.Unpack(BridgeMetadataCarry.Pack(sent)).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);

        // As the receiving job stores and reads them.
        var stored = MetadataSerializer.Deserialize(MetadataSerializer.Serialize(restored));
        MetadataConvert.To<string>(stored["tenant"]).ShouldBe("t1");
        MetadataConvert.To<int>(stored["count"]).ShouldBe(42);
        MetadataConvert.To<double>(stored["ratio"]).ShouldBe(0.5);
        MetadataConvert.To<bool>(stored["priority"]).ShouldBeTrue();
        MetadataConvert.To<DateTime>(stored["at"]).ShouldBe(at);
        stored.ContainsKey("MaxRetries").ShouldBeFalse();
    }

    [TimedTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void Unpack_NothingOrNotAnObject_IsEmpty(string? packed)
    {
        BridgeMetadataCarry.Unpack(packed).ShouldBeEmpty();
    }

    [TimedFact]
    public void Unpack_ForgedWarpKeys_AreDropped()
    {
        var restored = BridgeMetadataCarry.Unpack("{\"tenant\":\"t1\",\"WarpSourceKind\":\"forged\",\"MaxRetries\":99}");

        restored.Select(x => x.Key).ShouldBe(["tenant"]);
    }
}
