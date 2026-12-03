using System.Globalization;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;

namespace Warp.Core.Services;

/// <summary>
/// Builds and parses the free-form <see cref="Counter"/> keys for per-job-TYPE and per-HANDLER execution
/// statistics (§8.19 / §4-decision-5 multi-app observability). These extend — but never overload — the
/// existing app-agnostic <c>stats:{outcome}</c> job-stats family. They live under their OWN top-level
/// prefixes (<see cref="Prefix"/> <c>"jobstat"</c> / <see cref="AppPrefix"/> <c>"jobstat-app"</c>) which are
/// DISJOINT from <c>stats:</c>:
/// <list type="bullet">
///   <item>The existing readers gate on <c>StartsWith("stats:succeeded:")</c> / <c>StartsWith("stats:failed:")</c>
///     (<c>DashboardStatsService.GetStatsHistory</c>) or exact key equality (<c>GetCombinedStatValue</c>).
///     <c>"jobstat"</c> starts with <c>'j'</c>, so it satisfies neither — an OLD-version deployment reading
///     the shared <see cref="Statistic"/> table can never mis-attribute these to succeeded/failed totals.</item>
///   <item>Conversely the parsers here gate on <c>parts[0] == "jobstat" / "jobstat-app"</c>, so they reject
///     every <c>stats:</c> key — the new reader never picks up the old family.</item>
/// </list>
/// Keys are colon-delimited. The dimension identifier (a job <see cref="Job.Type"/> / <see cref="Job.HandlerType"/>,
/// i.e. an assembly-qualified name — never contains <c>':'</c>) and the application (a low-cardinality config
/// identity) are passed through <see cref="Sanitize"/> so any stray <c>':'</c> is replaced with <c>'-'</c>,
/// GUARANTEEING the key parses unambiguously. Hourly keys end in the <c>yyyy-MM-dd-HH</c> bucket so the generic
/// hourly-stat prune in <c>ExpirationCleanup</c> (<c>HourlyStatisticsRetention</c>, 7 d) sweeps them for free;
/// lifetime totals + latency buckets carry no date suffix and persist. All keys ride the standard
/// <c>Counter → CounterAggregator → Statistic</c> fold — no new aggregation or cleanup machinery.
/// </summary>
internal static class JobStatsKeys
{
    public const string Prefix = "jobstat";

    public const string AppPrefix = "jobstat-app";

    // Dimension markers. The job's Type and (routed-message) HandlerType are the two axes.
    public const string TypeMarker = "type";
    public const string HandlerMarker = "handler";

    // Trailing outcome tokens. Only terminal EXECUTIONS are counted here (succeeded / failed) — a job that
    // fails-then-requeues emits nothing until it settles, so ExecutedCount = succeeded + failed is a clean
    // per-type/handler execution count with a real error-rate denominator. (The lifetime succeeded/failed/
    // deleted/requeued totals stay on the untouched "stats:" family.)
    public const string SucceededToken = "succeeded";
    public const string FailedToken = "failed";

    // Reserved trailing token for the per-dimension duration SUM (ms). Rides the same key layout + fold as
    // the outcome COUNT tokens so average latency (sum ÷ executed count) survives Job-row cleanup. Never an
    // outcome token, so the reader folds it into DurationSum, not the execution Total.
    public const string DurationToken = "dur";

    // Marker for the latency-histogram buckets (jobstat:{dim}:{id}:pct:{upperMs}) — length 5, Total-only.
    public const string PctMarker = "pct";

    // Marker for the tiered time-series buckets (…:hist:{token}:{tier}:{stamp}, §8.30). The trailing
    // {tier}:{stamp} (m5/h1/d1 + date) is what StatisticRollup downsamples and prunes on.
    public const string HistoryMarker = "hist";

    // Marker for the tiered latency-histogram buckets (…:pcth:{upperMs}:{tier}:{stamp}) — the windowed
    // counterpart of the lifetime Pct histogram, so percentiles can be computed over a rolling window.
    public const string PctHistoryMarker = "pcth";

    // Ascending latency-bucket upper bounds (ms); trailing int.MaxValue is the "> 300000 ms" catch-all. The job
    // domain (jobstat + qwait) extends past the 10 s top of the HTTP-scale ladders (AdapterCounterKeys etc.) up to
    // 5 min, because job execution and queue-wait routinely run tens of seconds to minutes — a latency SLO with a
    // 30 s/60 s target must be able to observe (and breach) at that scale, not saturate at 10 s (§8.31). One call
    // increments the ONE bucket whose bound is the smallest >= its rounded ms (BucketFor); the extra rungs add no
    // hot-path cost. QueueWaitKeys.Buckets mirrors this array exactly.
    public static readonly int[] Buckets = [5, 10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 10000, 30000, 60000, 300000, int.MaxValue];

    public static string Total(string dimension, string id, string token) => $"{Prefix}:{dimension}:{id}:{token}";

    public static string Pct(string dimension, string id, int upperMs) => $"{Prefix}:{dimension}:{id}:{PctMarker}:{upperMs.ToString(CultureInfo.InvariantCulture)}";

    // tierSuffix is MetricTiers.Suffix(...) — ":{marker}:{stamp}" (e.g. ":m5:2026-08-02-14-25").
    public static string History(string dimension, string id, string token, string tierSuffix) => $"{Prefix}:{dimension}:{id}:{HistoryMarker}:{token}{tierSuffix}";

    public static string PctHistory(string dimension, string id, int upperMs, string tierSuffix) => $"{Prefix}:{dimension}:{id}:{PctHistoryMarker}:{upperMs.ToString(CultureInfo.InvariantCulture)}{tierSuffix}";

    public static string AppTotal(string application, string dimension, string id, string token) => $"{AppPrefix}:{application}:{dimension}:{id}:{token}";

    public static string AppHistory(string application, string dimension, string id, string token, string tierSuffix) => $"{AppPrefix}:{application}:{dimension}:{id}:{HistoryMarker}:{token}{tierSuffix}";

    // The hourly bucket label (UTC) a timestamp falls in — the trailing segment of a history key. Same
    // "yyyy-MM-dd-HH" format the existing job-stats history and the generic hourly-stat cleanup use.
    public static string HourBucket(DateTime timestampUtc) => timestampUtc.ToString("yyyy-MM-dd-HH", CultureInfo.InvariantCulture);

    // Smallest bucket upper bound that is >= the rounded duration. Buckets is ascending and ends in
    // int.MaxValue, so First always matches.
    public static int BucketFor(int durationMs) => Buckets.First(bound => durationMs <= bound);

    // Replaces any stray ':' with '-' so the dimension id / application are GUARANTEED colon-free and the
    // colon-delimited key parses unambiguously. A no-op for real assembly-qualified type names and config
    // identities (which never contain ':'), but a correctness guarantee rather than an assumption.
    public static string Sanitize(string value) => value.Replace(':', '-');

    /// <summary>
    /// Produces every per-type + per-handler execution counter for one finalized job. Counter construction
    /// only — no reads, no orchestration — so it is safe to call on the worker fetch/execute hot path
    /// (§0.2/§6.1). Emits, for the TYPE dimension (and the HANDLER dimension when <see cref="Job.HandlerType"/>
    /// is set): the per-outcome count, a duration-sum + latency-histogram bucket (when a duration is known),
    /// and hourly-bucketed count + duration; plus the same under the per-application slice when
    /// <paramref name="application"/> is set (histogram omitted there to bound volume — application is a
    /// low-cardinality identity, so avg via dur-sum is the floor for that slice).
    /// </summary>
    public static List<Counter> Build(Job job, string outcomeToken, double? durationMs, string? application, string tierSuffix)
    {
        // Sized for the most a job can add (two dimensions, MaxPerDimension each): it was grown by doubling,
        // which showed as most of this method's time on a worker profile.
        var counters = new List<Counter>(2 * MaxPerDimension);
        var sample = Sample(job, outcomeToken, durationMs, application, tierSuffix);
        Expand(sample, 1, sample.DurationMs ?? 0, (key, value) => counters.Add(new Counter { Key = key, Value = (int)value }));

        return counters;
    }

    /// <summary>
    /// One job's statistics as a <see cref="JobStatSample"/>, carried instead of its keys (§8.19). The duration
    /// is rounded here, per job, exactly as <see cref="Build"/> rounds it.
    /// </summary>
    public static JobStatSample Sample(Job job, string outcomeToken, double? durationMs, string? application, string tierSuffix) =>
        new(
            job.Type,
            job.HandlerType,
            outcomeToken,
            durationMs.HasValue ? (int)Math.Round(durationMs.Value, MidpointRounding.AwayFromZero) : null,
            application,
            tierSuffix);

    /// <summary>
    /// The counter keys of <paramref name="count"/> jobs that share <paramref name="sample"/>'s group
    /// (<see cref="JobStatSample.SameGroupAs"/>), with their summed values: each count key gets
    /// <paramref name="count"/>, each duration key <paramref name="durationSum"/>. For one job this is exactly
    /// <see cref="Build"/>, key for key and in the same order.
    /// </summary>
    public static void Expand(in JobStatSample sample, long count, long durationSum, Action<string, long> add)
    {
        AppendDimension(TypeMarker, sample.Type, sample, count, durationSum, add);
        AppendDimension(HandlerMarker, sample.HandlerType, sample, count, durationSum, add);
    }

    // Parses a lifetime total key (jobstat:{dim}:{id}:{token}). Returns false for pct / history keys (which
    // are longer) and every non-"jobstat" key. token is an outcome (succeeded/failed) or DurationToken.
    public static bool TryParseTotal(string key, out string dimension, out string id, out string token)
    {
        dimension = string.Empty;
        id = string.Empty;
        token = string.Empty;

        var parts = key.Split(':');
        if (parts.Length != 4)
        {
            return false;
        }

        if (!string.Equals(parts[0], Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        dimension = parts[1];
        id = parts[2];
        token = parts[3];

        return true;
    }

    // Parses a latency-histogram bucket key (jobstat:{dim}:{id}:pct:{upperMs}). Disjoint from TryParseTotal
    // (length 5 vs 4) and TryParseHistory (marker "pct" vs "hist").
    public static bool TryParsePct(string key, out string dimension, out string id, out int upperMs)
    {
        dimension = string.Empty;
        id = string.Empty;
        upperMs = 0;

        var parts = key.Split(':');
        if (parts.Length != 5)
        {
            return false;
        }

        if (!string.Equals(parts[0], Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(parts[3], PctMarker, StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out upperMs))
        {
            return false;
        }

        dimension = parts[1];
        id = parts[2];

        return true;
    }

    // Parses a tiered history key (jobstat:{dim}:{id}:hist:{token}:{tier}:{stamp}). Disjoint from the lifetime
    // parsers (length + marker) and from TryParsePctHistory (marker hist vs pcth).
    public static bool TryParseHistory(string key, out string dimension, out string id, out string token, out MetricTier tier, out DateTime bucket)
    {
        dimension = string.Empty;
        id = string.Empty;
        token = string.Empty;
        tier = default;
        bucket = default;

        var parts = key.Split(':');
        if (parts.Length != 7 || !string.Equals(parts[0], Prefix, StringComparison.Ordinal) || !string.Equals(parts[3], HistoryMarker, StringComparison.Ordinal))
        {
            return false;
        }

        if (!MetricTiers.TryParse(parts[5], parts[6], out tier, out bucket))
        {
            return false;
        }

        dimension = parts[1];
        id = parts[2];
        token = parts[4];

        return true;
    }

    // Parses a tiered latency-histogram key (jobstat:{dim}:{id}:pcth:{upperMs}:{tier}:{stamp}).
    public static bool TryParsePctHistory(string key, out string dimension, out string id, out int upperMs, out MetricTier tier, out DateTime bucket)
    {
        dimension = string.Empty;
        id = string.Empty;
        upperMs = 0;
        tier = default;
        bucket = default;

        var parts = key.Split(':');
        if (parts.Length != 7 || !string.Equals(parts[0], Prefix, StringComparison.Ordinal) || !string.Equals(parts[3], PctHistoryMarker, StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out upperMs))
        {
            return false;
        }

        if (!MetricTiers.TryParse(parts[5], parts[6], out tier, out bucket))
        {
            return false;
        }

        dimension = parts[1];
        id = parts[2];

        return true;
    }

    // Parses a per-app total key (jobstat-app:{app}:{dim}:{id}:{token}). Returns false for the per-app
    // history keys (length 7) and every "jobstat:" / "stats:" key.
    public static bool TryParseApp(string key, out string application, out string dimension, out string id, out string token)
    {
        application = string.Empty;
        dimension = string.Empty;
        id = string.Empty;
        token = string.Empty;

        var parts = key.Split(':');
        if (parts.Length != 5)
        {
            return false;
        }

        if (!string.Equals(parts[0], AppPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        application = parts[1];
        dimension = parts[2];
        id = parts[3];
        token = parts[4];

        return true;
    }

    // Parses a per-app tiered history key (jobstat-app:{app}:{dim}:{id}:hist:{token}:{tier}:{stamp}).
    // Disjoint counterpart to TryParseApp.
    public static bool TryParseAppHistory(string key, out string application, out string dimension, out string id, out string token, out MetricTier tier, out DateTime bucket)
    {
        application = string.Empty;
        dimension = string.Empty;
        id = string.Empty;
        token = string.Empty;
        tier = default;
        bucket = default;

        var parts = key.Split(':');
        if (parts.Length != 8 || !string.Equals(parts[0], AppPrefix, StringComparison.Ordinal) || !string.Equals(parts[4], HistoryMarker, StringComparison.Ordinal))
        {
            return false;
        }

        if (!MetricTiers.TryParse(parts[6], parts[7], out tier, out bucket))
        {
            return false;
        }

        application = parts[1];
        dimension = parts[2];
        id = parts[3];
        token = parts[5];

        return true;
    }

    // Total + history, the duration pair and the two percentile buckets, then the per-application total,
    // history and duration pair.
    internal const int MaxPerDimension = 10;

    private static readonly TierKeyCache<KeyLookup> KeyCache = new();

    private static void AppendDimension(string dimension, string? rawId, in JobStatSample sample, long count, long durationSum, Action<string, long> add)
    {
        if (rawId is null)
        {
            return;
        }

        var outcomeToken = sample.OutcomeToken;
        var tierSuffix = sample.TierSuffix;
        add(Key(KeyKind.Total, dimension, rawId, outcomeToken, 0, null, tierSuffix), count);
        add(Key(KeyKind.History, dimension, rawId, outcomeToken, 0, null, tierSuffix), count);

        if (sample.DurationMs is { } durMs)
        {
            var bucket = BucketFor(durMs);

            add(Key(KeyKind.Total, dimension, rawId, DurationToken, 0, null, tierSuffix), durationSum);
            add(Key(KeyKind.History, dimension, rawId, DurationToken, 0, null, tierSuffix), durationSum);

            // Lifetime pct (dashboard's all-time percentiles) + the tiered pcth bucket (windowed percentiles).
            add(Key(KeyKind.Pct, dimension, rawId, string.Empty, bucket, null, tierSuffix), count);
            add(Key(KeyKind.PctHistory, dimension, rawId, string.Empty, bucket, null, tierSuffix), count);
        }

        if (sample.Application is not { } application)
        {
            return;
        }

        add(Key(KeyKind.AppTotal, dimension, rawId, outcomeToken, 0, application, tierSuffix), count);
        add(Key(KeyKind.AppHistory, dimension, rawId, outcomeToken, 0, application, tierSuffix), count);

        if (sample.DurationMs.HasValue)
        {
            add(Key(KeyKind.AppTotal, dimension, rawId, DurationToken, 0, application, tierSuffix), durationSum);
            add(Key(KeyKind.AppHistory, dimension, rawId, DurationToken, 0, application, tierSuffix), durationSum);
        }
    }

    // One finalized job builds ~20 keys, each embedding the job's assembly-qualified type and handler
    // names, the same for every job of that type and outcome within a tier bucket (TierKeyCache).
    private static string Key(KeyKind kind, string dimension, string rawId, string token, int bucket, string? application, string tierSuffix) =>
        KeyCache.GetOrAdd(tierSuffix, new KeyLookup(kind, dimension, rawId, token, bucket, application), BuildKey);

    private static string BuildKey(KeyLookup lookup, string tierSuffix)
    {
        var id = Sanitize(lookup.RawId);
        var app = lookup.Application is null ? null : Sanitize(lookup.Application);

        return lookup.Kind switch
        {
            KeyKind.Total => Total(lookup.Dimension, id, lookup.Token),
            KeyKind.History => History(lookup.Dimension, id, lookup.Token, tierSuffix),
            KeyKind.Pct => Pct(lookup.Dimension, id, lookup.Bucket),
            KeyKind.PctHistory => PctHistory(lookup.Dimension, id, lookup.Bucket, tierSuffix),
            KeyKind.AppTotal => AppTotal(app!, lookup.Dimension, id, lookup.Token),
            _ => AppHistory(app!, lookup.Dimension, id, lookup.Token, tierSuffix),
        };
    }

    private enum KeyKind
    {
        Total = 1,
        History = 2,
        Pct = 3,
        PctHistory = 4,
        AppTotal = 5,
        AppHistory = 6,
    }

    private readonly record struct KeyLookup(KeyKind Kind, string Dimension, string RawId, string Token, int Bucket, string? Application);
}
