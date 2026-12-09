using System.Globalization;
using Warp.Core.Models;

namespace Warp.Core.Bridging;

// Reads the bridge's source/target facts back from a job's metadata for the dashboard. Tolerant: metadata is an
// open dictionary a host can also write, so a value of the wrong shape is skipped, never thrown on.
internal static class BridgeJobFacts
{
    public sealed record Facts(JobBridgeSourceModel? Source, JobBridgeTargetModel? Target);

    public static JobBridgeSourceModel? ReadSource(IReadOnlyDictionary<string, object> metadata, DateTime createTime)
    {
        var kind = Text(metadata, BridgeMetadataKeys.SourceKind);
        var address = Text(metadata, BridgeMetadataKeys.SourceAddress);
        if (kind is null || address is null)
        {
            return null;
        }

        var sentAt = Time(metadata, BridgeMetadataKeys.SourceSentAt);

        return new JobBridgeSourceModel
        {
            Kind = kind,
            Address = address,
            MessageId = Text(metadata, BridgeMetadataKeys.SourceMessageId),
            SentAt = sentAt,
            WaitMs = sentAt is { } sent ? Math.Max(0, (createTime - sent).TotalMilliseconds) : null,
            Attempt = Number(metadata, BridgeMetadataKeys.SourceAttempt),
            SenderJobId = Guid.TryParse(Text(metadata, BridgeMetadataKeys.SourceSenderJobId), out var sender) ? sender : null,
            ViaKind = Text(metadata, BridgeMetadataKeys.SourceViaKind),
            ViaAddress = Text(metadata, BridgeMetadataKeys.SourceViaAddress),
            ViaMessageId = Text(metadata, BridgeMetadataKeys.SourceViaMessageId),
        };
    }

    public static JobBridgeTargetModel? ReadTarget(IReadOnlyDictionary<string, object> metadata)
    {
        var kind = Text(metadata, BridgeMetadataKeys.TargetKind);
        var address = Text(metadata, BridgeMetadataKeys.TargetAddress);
        if (kind is null || address is null)
        {
            return null;
        }

        return new JobBridgeTargetModel
        {
            Kind = kind,
            Address = address,
            MessageId = Text(metadata, BridgeMetadataKeys.TargetMessageId),
        };
    }

    private static string? Text(IReadOnlyDictionary<string, object> metadata, string key) =>
        metadata.GetValueOrDefault(key) is { } value && Convert.ToString(value, CultureInfo.InvariantCulture) is { Length: > 0 } text
            ? text
            : null;

    private static DateTime? Time(IReadOnlyDictionary<string, object> metadata, string key) =>
        DateTime.TryParse(Text(metadata, key), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time)
            ? time
            : null;

    private static int? Number(IReadOnlyDictionary<string, object> metadata, string key) =>
        int.TryParse(Text(metadata, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;
}
