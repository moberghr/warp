using System.Collections.Concurrent;

namespace Warp.Core.Services;

/// <summary>
/// Counter keys the worker builds for every job (<see cref="JobStatsKeys"/>, <see cref="QueueWaitKeys"/>) are
/// the same for every job with the same inputs within one tier bucket, and each embeds a queue or an
/// assembly-qualified type name: formatting them per job was the largest share of the strings the worker
/// allocated. Cached per tier bucket (the cache starts over when the bucket changes, so it does not grow with
/// time) and capped; past the cap a key is built per call, as before.
/// </summary>
internal sealed class TierKeyCache<TLookup>
    where TLookup : notnull
{
    private const int MaxCachedKeys = 10_000;

    private volatile Generation _current = new(string.Empty);

    public string GetOrAdd(string tierSuffix, TLookup lookup, Func<TLookup, string, string> build)
    {
        var generation = _current;
        if (!string.Equals(generation.TierSuffix, tierSuffix, StringComparison.Ordinal))
        {
            generation = new Generation(tierSuffix);
            _current = generation;
        }

        if (generation.Keys.TryGetValue(lookup, out var key))
        {
            return key;
        }

        key = build(lookup, tierSuffix);
        if (generation.Keys.Count < MaxCachedKeys)
        {
            generation.Keys.TryAdd(lookup, key);
        }

        return key;
    }

    private sealed class Generation(string tierSuffix)
    {
        public string TierSuffix { get; } = tierSuffix;

        public ConcurrentDictionary<TLookup, string> Keys { get; } = new();
    }
}
