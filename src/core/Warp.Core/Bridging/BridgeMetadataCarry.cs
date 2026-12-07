using System.Reflection;
using Warp.Core.Handlers;

namespace Warp.Core.Bridging;

// The sending job's host metadata across a bridge (the warp-metadata attribute). Only the host's keys cross; Warp's own
// never do. A key is Warp's own when it
// - starts with "Warp" (the bridge's WarpSource*/WarpTarget* facts, and any key Warp adds later under its name),
// - starts with "attr." (a received message's attributes, copied by a listener), or
// - is a property of an IJobMetadata interface declared in Warp.Core (the policy stamps and deadlines: retry, timeout,
//   rate limit, concurrency, NoRestart).
// A host's own IJobMetadata interfaces live in its assemblies, so their keys cross.
internal static class BridgeMetadataCarry
{
    private const string WarpPrefix = "Warp";

    private static readonly HashSet<string> PolicyKeys = typeof(IJobMetadata).Assembly
        .GetTypes()
        .Where(x => x.IsInterface && x != typeof(IJobMetadata) && typeof(IJobMetadata).IsAssignableFrom(x))
        .SelectMany(x => x.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        .Select(x => x.Name)
        .ToHashSet(StringComparer.Ordinal);

    public static bool IsWarpKey(string key) =>
        key.StartsWith(WarpPrefix, StringComparison.Ordinal)
        || key.StartsWith(BridgeMetadataKeys.AttributePrefix, StringComparison.Ordinal)
        || PolicyKeys.Contains(key);

    // The host's entries as one JSON object, or null when there are none.
    public static string? Pack(IReadOnlyDictionary<string, object> metadata)
    {
        var carried = metadata
            .Where(x => !IsWarpKey(x.Key))
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);

        return MetadataSerializer.Serialize(carried);
    }

    // The entries of a warp-metadata attribute, Warp's own keys dropped (a sender cannot set them); empty when the value
    // is not a JSON object.
    public static IEnumerable<KeyValuePair<string, object>> Unpack(string? packed)
    {
        Dictionary<string, object> entries;
        try
        {
            entries = MetadataSerializer.Deserialize(packed);
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }

        return entries.Where(x => !IsWarpKey(x.Key));
    }
}
