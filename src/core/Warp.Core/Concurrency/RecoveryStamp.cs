using Warp.Core.Handlers;

namespace Warp.Core.Concurrency;

// What crash recovery writes into the metadata of a job it requeues (#585). The job's earlier run may still hold its
// concurrency slot through a database session nobody closed (a frozen worker, or one cut off from the database), so a
// Skip-mode refusal of the next attempt is not a duplicate: the concurrency behaviour reschedules it until WaitUntil
// instead of deleting it. Read from the metadata the worker already hands to the pipeline, so no statement is added.
// Removed when an attempt acquires its slot and by a manual requeue; then a Skip refusal deletes the job as before.
internal static class RecoveryStamp
{
    // Warp-prefixed: a bridge send never carries Warp's keys and a received message cannot set them
    // (BridgeMetadataCarry), and an application's own metadata keys cannot collide with them.
    public const string RecoveredAtKey = "WarpRecoveredAt";

    // Absent when MaxJobRecoveries is null: the attempt waits for as long as the earlier session lives.
    public const string WaitUntilKey = "WarpRecoveryWaitUntil";

    public static string? Stamp(string? metadataJson, DateTime now, DateTime? waitUntil)
    {
        var metadata = MetadataSerializer.Deserialize(metadataJson);
        metadata[RecoveredAtKey] = now;
        if (waitUntil is { } until)
        {
            metadata[WaitUntilKey] = until;
        }
        else
        {
            metadata.Remove(WaitUntilKey);
        }

        return MetadataSerializer.Serialize(metadata);
    }

    public static bool IsStamped(Dictionary<string, object> metadata, out DateTime? waitUntil)
    {
        waitUntil = metadata.TryGetValue(WaitUntilKey, out var value) ? MetadataConvert.To<DateTime?>(value) : null;

        return metadata.ContainsKey(RecoveredAtKey);
    }

    public static void Clear(Dictionary<string, object> metadata)
    {
        metadata.Remove(RecoveredAtKey);
        metadata.Remove(WaitUntilKey);
    }

    // The metadata without the stamp, or null when it carried none (nothing to write).
    public static string? ClearedOrNull(string? metadataJson, out bool changed)
    {
        changed = false;
        if (metadataJson == null || !metadataJson.Contains(RecoveredAtKey, StringComparison.Ordinal))
        {
            return null;
        }

        var metadata = MetadataSerializer.Deserialize(metadataJson);
        var hadDeadline = metadata.Remove(WaitUntilKey);
        changed = metadata.Remove(RecoveredAtKey) || hadDeadline;

        return MetadataSerializer.Serialize(metadata);
    }

    // The bound of the wait, from the recovery limit: the time the limit would have given lost runs of the job.
    public static DateTime? WaitUntil(DateTime now, TimeSpan invisibilityTimeout, int? maxRecoveries)
    {
        if (maxRecoveries is not { } limit)
        {
            return null;
        }

        var room = DateTime.MaxValue - now;

        return invisibilityTimeout.Ticks > 0 && limit > room.Ticks / invisibilityTimeout.Ticks
            ? DateTime.MaxValue
            : now + (invisibilityTimeout * limit);
    }
}
