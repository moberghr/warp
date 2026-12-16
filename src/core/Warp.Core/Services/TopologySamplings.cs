using Warp.Core.Data;

namespace Warp.Core.Services;

internal static class TopologySamplings
{
    // One entry per name in `adapters`, each under its own spelling. Two definitions a case-sensitive database keeps
    // apart can be one name to `spellings`: both then get the ratio of their calls together.
    public static Dictionary<string, TopologySampling> ByAdapter(
        IReadOnlyCollection<string> adapters,
        StoreKeySpellings spellings,
        IReadOnlyDictionary<string, (long Successes, long Failures)> counters,
        IReadOnlyCollection<(string Adapter, bool Success, long Count)> rows)
    {
        var kept = rows.ToLookup(x => spellings.Of(StoreKeyDimension.Adapter, x.Adapter), StringComparer.Ordinal);

        return adapters
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(
                x => x,
                x =>
                {
                    var name = spellings.Of(StoreKeyDimension.Adapter, x);
                    var counted = counters.GetValueOrDefault(name);

                    return Of(counted.Successes, counted.Failures, kept[name].Where(y => y.Success).Sum(y => y.Count), kept[name].Where(y => !y.Success).Sum(y => y.Count));
                },
                StringComparer.Ordinal);
    }

    // Failures are never sampled, so a counter/row gap in failures means rows were trimmed or dropped (lower bound), and
    // the success ratio is the keep ratio (sampling, and any trimming of successes, scaled back up).
    public static TopologySampling Of(long counterSuccesses, long counterFailures, long rowSuccesses, long rowFailures)
    {
        var lowerBound = counterFailures > rowFailures;
        if (rowSuccesses == 0)
        {
            return new TopologySampling(1, SuccessesNotRecorded: counterSuccesses > 0, lowerBound);
        }

        return new TopologySampling(Math.Max(1, (double)counterSuccesses / rowSuccesses), SuccessesNotRecorded: false, lowerBound);
    }
}
