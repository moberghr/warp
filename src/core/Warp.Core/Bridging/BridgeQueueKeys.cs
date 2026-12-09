using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Warp.Core.Data.Entities;
using Warp.Core.Services;

namespace Warp.Core.Bridging;

// The Counter keys of the Queues page (#441), written off the worker path and folded like every other family:
// Counter → CounterAggregator → Statistic, then StatisticRollup coarsens the tiers (§6.2, §8.30). A queue is named in
// a key by a short hash of its kind and address (an SQS URL is too long for a key segment); its identity row maps the
// hash back. Disjoint first segment "bridgeq". Shapes:
//   bridgeq:{id}:hist:{token}:{tier}:{stamp}        counts per bucket (received, sent, failures...)
//   bridgeq:{id}.wait:pcth:{upperMs}:{tier}:{stamp}  time in the external queue (sent time → received)
//   bridgeq:{id}.send:pcth:{upperMs}:{tier}:{stamp}  time a send took
// The two histograms reuse the pct/pcth bucket histogram of jobstat and qwait (§8.26), with a ladder that reaches a day:
// a message can wait in a backlogged queue far longer than a job waits for a worker.
internal static class BridgeQueueKeys
{
    public const string Prefix = "bridgeq";
    public const string HistoryMarker = "hist";
    public const string PctHistoryMarker = "pcth";
    public const string WaitHistogram = "wait";
    public const string SendHistogram = "send";

    public const string Received = "received";
    public const string Duplicate = "duplicate";
    public const string Unmapped = "unmapped";
    public const string ReceiveFailed = "receive-failed";
    public const string Sent = "sent";
    public const string SendFailed = "send-failed";

    public static readonly int[] Buckets =
        [5, 10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 10000, 30000, 60000, 300000, 900000, 3600000, 21600000, 86400000, int.MaxValue];

    public static string QueueId(string kind, string address)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}\n{address}"));

        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    public static string History(string queueId, string token, string tierSuffix) => $"{Prefix}:{queueId}:{HistoryMarker}:{token}{tierSuffix}";

    public static string Histogram(string queueId, string histogram, int upperMs, string tierSuffix) =>
        $"{Prefix}:{queueId}.{histogram}:{PctHistoryMarker}:{upperMs.ToString(CultureInfo.InvariantCulture)}{tierSuffix}";

    public static int BucketFor(double ms)
    {
        var clamped = Math.Min(int.MaxValue, Math.Max(0, ms));

        return Buckets.First(x => clamped <= x);
    }

    public static Counter Count(string queueId, string token, int value, string tierSuffix) =>
        new() { Key = History(queueId, token, tierSuffix), Value = value };

    public static Counter Sample(string queueId, string histogram, double ms, string tierSuffix) =>
        new() { Key = Histogram(queueId, histogram, BucketFor(ms), tierSuffix), Value = 1 };

    // One counter per key: a batch of samples in one save adds one row per distinct key, not one per sample.
    public static IEnumerable<Counter> Merge(IEnumerable<Counter> counters) =>
        counters
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new Counter { Key = x.Key, Value = x.Sum(y => y.Value) })
            .Where(x => x.Value > 0);

    // Parses a time-bucketed bridgeq key (base key without its tier suffix): the queue id, and either a count token or a
    // histogram and its bucket.
    public static bool TryParse(string baseKey, out string queueId, out string? token, out string? histogram, out int upperMs)
    {
        queueId = string.Empty;
        token = null;
        histogram = null;
        upperMs = 0;
        var parts = baseKey.Split(':');
        if (parts.Length != 4 || !string.Equals(parts[0], Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(parts[2], HistoryMarker, StringComparison.Ordinal))
        {
            queueId = parts[1];
            token = parts[3];

            return true;
        }

        var dot = parts[1].IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || !string.Equals(parts[2], PctHistoryMarker, StringComparison.Ordinal) || !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out upperMs))
        {
            return false;
        }

        queueId = parts[1][..dot];
        histogram = parts[1][(dot + 1)..];

        return true;
    }

    // The bucket upper bound below which `percentile` of the samples fall; the overflow bucket reads as the last bound.
    public static double? Percentile(IReadOnlyDictionary<int, long> buckets, int percentile)
    {
        var total = buckets.Values.Sum();
        if (total == 0)
        {
            return null;
        }

        var threshold = (long)Math.Ceiling(Math.Clamp(percentile / 100.0, 0, 1) * total);
        long cumulative = 0;
        foreach (var bound in Buckets)
        {
            cumulative += buckets.GetValueOrDefault(bound);
            if (cumulative >= threshold)
            {
                return bound == int.MaxValue ? Buckets[^2] : bound;
            }
        }

        return Buckets[^2];
    }

    public static string TierSuffix(DateTime utc, int fineMinutes) => MetricTiers.Suffix(MetricTier.Fine, utc, fineMinutes);
}
