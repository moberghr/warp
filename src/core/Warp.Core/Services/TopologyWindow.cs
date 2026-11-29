namespace Warp.Core.Services;

/// <summary>
/// Resolves a <see cref="TopologyQuery"/> to a concrete window, clamped to job retention. Completed jobs are deleted
/// after <c>JobExpirationTimeout</c> while failed jobs are kept forever, so a window reaching past retention would
/// show mostly failures and every error rate would read high: the start is moved to the retention edge instead.
/// A preset ends at "now" rounded down to <see cref="Granularity"/>, so requests inside the same 30 s share a cache key.
/// </summary>
internal readonly record struct TopologyWindow(DateTime From, DateTime To, bool RetentionClamped)
{
    public static readonly TimeSpan Granularity = TimeSpan.FromSeconds(30);

    private static readonly Dictionary<string, TimeSpan> Presets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["15m"] = TimeSpan.FromMinutes(15),
        ["1h"] = TimeSpan.FromHours(1),
        ["6h"] = TimeSpan.FromHours(6),
        ["24h"] = TimeSpan.FromHours(24),
    };

    public static TopologyWindow Resolve(TopologyQuery query, DateTime now, TimeSpan retention)
    {
        var roundedNow = new DateTime(now.Ticks - (now.Ticks % Granularity.Ticks), DateTimeKind.Utc);
        var retentionStart = roundedNow - retention;

        var (from, to) = Requested(query, roundedNow);

        if (to <= retentionStart)
        {
            throw new TopologyQueryValidationException($"The window ends before job retention starts ({retentionStart:O}); completed jobs older than that are already deleted.", nameof(query));
        }

        return from < retentionStart
            ? new TopologyWindow(retentionStart, to, RetentionClamped: true)
            : new TopologyWindow(from, to, RetentionClamped: false);
    }

    private static (DateTime From, DateTime To) Requested(TopologyQuery query, DateTime roundedNow)
    {
        var hasExplicit = query.From is not null || query.To is not null;

        if (!string.IsNullOrWhiteSpace(query.Range) && hasExplicit)
        {
            throw new TopologyQueryValidationException("Pass either range or from/to, not both.", nameof(query));
        }

        if (hasExplicit)
        {
            if (query.From is not { } from || query.To is not { } to)
            {
                throw new TopologyQueryValidationException("from and to must be passed together.", nameof(query));
            }

            var fromUtc = ToUtc(from);
            var toUtc = ToUtc(to);
            if (fromUtc >= toUtc)
            {
                throw new TopologyQueryValidationException("from must be before to.", nameof(query));
            }

            return (fromUtc, toUtc);
        }

        var range = string.IsNullOrWhiteSpace(query.Range) ? "1h" : query.Range;
        if (!Presets.TryGetValue(range, out var span))
        {
            throw new TopologyQueryValidationException($"Unknown range '{range}'. Use one of: {string.Join(", ", Presets.Keys)}.", nameof(query));
        }

        return (roundedNow - span, roundedNow);
    }

    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
