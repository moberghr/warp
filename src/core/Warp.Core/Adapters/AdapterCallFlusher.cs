using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core.Buffering;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;

namespace Warp.Core.Adapters;

/// <summary>
/// Drains the <see cref="DbAdapterCallRecorder"/> channel and persists completed adapter calls in
/// batches. Each drained batch runs on a fresh DI scope created via <see cref="IServiceScopeFactory"/>
/// (§0.5) resolving Warp's own context (<c>IWarpContext</c>, §2.14) — adapters run in non-server processes
/// (publisher-only / dashboard-only) that have no server context, so the call log lands on the Warp context
/// that <c>AddWarp</c> registers (the user's <typeparamref name="TContext"/> only when no provider supports it). One <c>SaveChanges</c> per batch writes the
/// <see cref="AdapterCallLog"/> rows, the write-optimised <see cref="Counter"/> rows (§6.2), and any
/// lazy <see cref="AdapterDefinition.LastSeenAt"/> refresh. A failed flush is logged at Warning and the
/// batch is dropped; the caller never observes recording failures.
/// </summary>
internal sealed class AdapterCallFlusher<TContext> : DrainService<AdapterCallRecord>
    where TContext : DbContext
{
    private readonly DbAdapterCallRecorder _recorder;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AdapterRegistry _registry;
    private readonly TimeProvider _timeProvider;
    private readonly WarpConfiguration _configuration;
    private readonly ILogger<AdapterCallFlusher<TContext>> _logger;

    public AdapterCallFlusher(
        DbAdapterCallRecorder recorder,
        IServiceScopeFactory scopeFactory,
        AdapterRegistry registry,
        TimeProvider timeProvider,
        IOptions<WarpConfiguration> configuration,
        ILogger<AdapterCallFlusher<TContext>> logger)
    {
        _recorder = recorder;
        _scopeFactory = scopeFactory;
        _registry = registry;
        _timeProvider = timeProvider;
        _configuration = configuration.Value;
        _logger = logger;
    }

    // The loop and the budgeted shutdown drain live in DrainService; this class only persists a batch.
    protected override ChannelReader<AdapterCallRecord> Reader => _recorder.Reader;

    protected override int BatchSize => _configuration.CallLogFlushBatchSize;

    protected override TimeSpan ShutdownDrainBudget => AdapterFlush.ShutdownDrainBudget;

    protected override void CompleteWriting() => _recorder.Complete();

    protected override Task FlushAsync(List<AdapterCallRecord> batch, CancellationToken cancellationToken) => FlushBatchAsync(batch, cancellationToken);

    private async Task FlushBatchAsync(List<AdapterCallRecord> batch, CancellationToken ct)
    {
        // Each PersistBatchAsync attempt runs on its own DI scope (§0.5) resolving a fresh Warp context; the
        // fallback drains a poison batch record-by-record so one bad row loses one row, not the batch.
        var scopes = new List<IServiceScope>();
        try
        {
            await PersistWithFallbackAsync(CreateContext, batch, _registry, _configuration, _timeProvider, _logger, ct);
        }
        finally
        {
            foreach (var scope in scopes)
            {
                scope.Dispose();
            }
        }

        DbContext CreateContext()
        {
            var scope = _scopeFactory.CreateScope();
            scopes.Add(scope);

            return scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
        }
    }

    /// <summary>
    /// Persists <paramref name="batch"/> in one <c>SaveChanges</c> via a fresh context from
    /// <paramref name="contextFactory"/>; on any non-cancellation failure it degrades to per-record
    /// persistence (fresh context each) so a single poison record — an over-long value that slipped the
    /// scope-side clamp, a constraint violation — loses only its own row/counters instead of taking the
    /// whole ≤500-record batch (counters included) down with it. Each failure logs a Warning identifying
    /// the adapter/operation. Extracted + internal so tests can drive the degrade path against a fixture
    /// context factory (§4.8) without racing the background drain loop.
    /// </summary>
    internal static async Task PersistWithFallbackAsync(
        Func<DbContext> contextFactory,
        List<AdapterCallRecord> batch,
        AdapterRegistry registry,
        WarpConfiguration configuration,
        TimeProvider timeProvider,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            await PersistBatchAsync(contextFactory(), batch, registry, configuration, timeProvider, ct);

            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down — drop the in-flight batch (diagnostics, not an audit trail).
            return;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Adapter call-log batch flush failed for {Count} record(s); degrading to per-record persistence.", batch.Count);
        }

        // SaveChanges is atomic, so the failed batch above committed nothing — re-persist every record
        // individually. The poison record(s) fail again and are dropped; the healthy siblings land.
        foreach (var record in batch)
        {
            try
            {
                await PersistBatchAsync(contextFactory(), [record], registry, configuration, timeProvider, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Adapter call-log record dropped for adapter {Adapter} operation {Operation}; sibling records persisted.", record.AdapterName, record.Operation);
            }
        }
    }

    /// <summary>
    /// Persists a batch of completed calls: one <see cref="AdapterCallLog"/> row (skipped when the record
    /// is <c>SuppressLog</c> — a FailuresOnly success) + the per-outcome <see cref="Counter"/> rows per
    /// record, plus a lazy <see cref="AdapterDefinition.LastSeenAt"/> upsert per distinct adapter.
    /// Counters and the definition upsert are always written regardless of <c>SuppressLog</c>. Extracted
    /// so tests can drive persistence directly against a
    /// fixture context (§4.8) without racing the background drain loop. One <c>SaveChanges</c> per
    /// batch — the flusher owns the operation, mirroring <c>CounterAggregator</c>.
    /// </summary>
    internal static async Task<int> PersistBatchAsync(
        DbContext context,
        IReadOnlyList<AdapterCallRecord> batch,
        AdapterRegistry registry,
        WarpConfiguration configuration,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        if (batch.Count == 0)
        {
            return 0;
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;

        // Every row and counter of a call is written under its definition's stored name. On SQL Server "Payments" and
        // "payments" are one definition, and readers look counters up by the definition's name, so a call recorded
        // under the other spelling would fold into keys nothing reads.
        var adapterNames = await UpsertDefinitionsAsync(context, batch, registry, now, ct);

        foreach (var recorded in batch)
        {
            var names = adapterNames[recorded.AdapterName];
            var record = string.Equals(recorded.AdapterName, names.Stored, StringComparison.Ordinal)
                ? recorded
                : recorded with { AdapterName = names.Stored };

            // SuppressLog (FailuresOnly success) skips the call-log ROW only — counters and the
            // definition upsert above stay unconditional so success denominators are never lost.
            if (!record.SuppressLog)
            {
                // The spelling the call was recorded with when that one is registered, else the one the group's
                // definition takes its options from.
                var options = registry.Resolve(registry.IsRegistered(recorded.AdapterName) ? recorded.AdapterName : names.Options);
                var retention = options.CallLogRetention ?? configuration.AdapterCallLogRetention;

                context.Set<AdapterCallLog>().Add(new AdapterCallLog
                {
                    AdapterName = record.AdapterName,
                    Operation = record.Operation,
                    GroupName = record.GroupName,
                    Timestamp = record.Timestamp,
                    DurationMs = record.DurationMs,
                    Attempts = record.Attempts,
                    Outcome = record.Outcome,
                    StatusCode = record.StatusCode,
                    ExceptionType = record.ExceptionType,
                    ExceptionMessage = record.ExceptionMessage,
                    RequestSummary = record.RequestSummary,
                    RequestHeaders = record.RequestHeaders,
                    ResponseHeaders = record.ResponseHeaders,
                    RequestBody = record.RequestBody,
                    ResponseBody = record.ResponseBody,
                    MachineName = record.MachineName,
                    TraceId = record.TraceId,
                    TagsJson = SerializeTags(record.Tags),
                    CorrelationId = record.CorrelationId,
                    Application = configuration.ApplicationName,
                    ExpireAt = record.Timestamp.Add(retention),
                });
            }

            AddCounters(context, record, configuration.ApplicationName);

            // Error-grouping inbox append (§8.29): a failed adapter call is an error signal. Gated on the
            // grouping disable switch and folded into the same SaveChanges as the call-log row above.
            if (configuration.ErrorGroupingInterval is not null && record.Outcome == AdapterCallOutcome.Failed)
            {
                var traceId = Guid.TryParseExact(record.TraceId, "N", out var g) ? g : (Guid?)null;

                context.Set<ErrorOccurrence>().Add(ErrorOccurrenceFactory.FromError(
                    ErrorSource.Adapter,
                    record.ExceptionType,
                    record.ExceptionMessage,
                    null,
                    $"{record.AdapterName}.{record.Operation}",
                    traceId,
                    configuration.ApplicationName,
                    record.Timestamp,
                    configuration.ApplicationVersion,
                    configuration.ApplicationEnvironment));
            }
        }

        await context.SaveChangesAsync(ct);

        return batch.Count;
    }

    private static void AddCounters(DbContext context, AdapterCallRecord record, string? application)
    {
        var outcome = AdapterCounterKeys.OutcomeToken(record.Outcome);

        // Adapter-level and per-operation counters cover the list + detail stats; both success and
        // failure outcomes are counted so error rates have a real denominator (SC4).
        context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.Total(record.AdapterName, outcome), Value = 1 });
        context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.Operation(record.AdapterName, record.Operation, outcome), Value = 1 });

        // Duration-SUM counters (ms) mirror the count counters so average latency (sum ÷ count) is
        // aggregate-backed and survives AdapterCallLog deletion. One dur counter per dimension per call
        // (not per outcome) — the denominator is the summed outcome counts above. Counter.Value is int; a
        // single call's ms comfortably fits.
        var durationMs = (int)Math.Round(record.DurationMs, MidpointRounding.AwayFromZero);
        context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.Total(record.AdapterName, AdapterCounterKeys.DurationToken), Value = durationMs });
        context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.Operation(record.AdapterName, record.Operation, AdapterCounterKeys.DurationToken), Value = durationMs });

        // Latency histogram: increment the ONE Total-dimension bucket whose upper bound is the smallest >=
        // the rounded ms (the read side walks these cumulatively for p90/p95/p99). Total dimension only —
        // not bucketed per-operation/per-group — to bound counter volume.
        context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.Pct(record.AdapterName, AdapterCounterKeys.BucketFor(durationMs)), Value = 1 });

        // Per-group counters (successes included) give real per-group error rates (SC15). Only written
        // when the call carried a group — group-less calls behave exactly as before.
        if (record.GroupName is not null)
        {
            context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.Group(record.AdapterName, record.GroupName, outcome), Value = 1 });
            context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.Group(record.AdapterName, record.GroupName, AdapterCounterKeys.DurationToken), Value = durationMs });
        }

        // Hourly time-series buckets (per-outcome count + duration sum) power the per-adapter performance
        // chart — volume, error rate and average latency over time. Aggregate-backed like everything above,
        // so the chart survives AdapterCallLog deletion and is unaffected by FailuresOnly/sampling; the key
        // ends in the date bucket so the generic 7-day hourly-stat cleanup prunes it with no bespoke sweep.
        var hour = AdapterCounterKeys.HourBucket(record.Timestamp);
        context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.History(record.AdapterName, outcome, hour), Value = 1 });
        context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.History(record.AdapterName, AdapterCounterKeys.DurationToken, hour), Value = durationMs });

        // Per-application slice (§8.19 multi-app observability): only when this process opted into an
        // ApplicationName. Emitted IN ADDITION to the app-agnostic keys above (never instead) under a
        // DISJOINT top-level prefix ("adapter-app") that the existing "adapter:" readers/parsers provably
        // reject — an old-version deployment reading the shared Statistic table can never mis-attribute
        // these. Count + duration-sum + hourly history so per-app avg latency survives AdapterCallLog
        // deletion and rides the generic hourly-stat prune. Group-less (application is low-cardinality).
        if (application is not null)
        {
            context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.AppTotal(application, record.AdapterName, outcome), Value = 1 });
            context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.AppTotal(application, record.AdapterName, AdapterCounterKeys.DurationToken), Value = durationMs });
            context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.AppHistory(application, record.AdapterName, outcome, hour), Value = 1 });
            context.Set<Counter>().Add(new Counter { Key = AdapterCounterKeys.AppHistory(application, record.AdapterName, AdapterCounterKeys.DurationToken, hour), Value = durationMs });
        }
    }

    // Maps each name of the batch (matched as the database compares names) to the spelling its definition is stored
    // with, which for a new definition is the spelling whose options apply, and to the spelling whose registration
    // supplies the options.
    private static async Task<Dictionary<string, AdapterNames>> UpsertDefinitionsAsync(
        DbContext context,
        IReadOnlyList<AdapterCallRecord> batch,
        AdapterRegistry registry,
        DateTime now,
        CancellationToken ct)
    {
        // Matched as the database compares names (StoreKeyComparer): the name has a unique index, and on SQL Server
        // "Stripe" and "stripe" are one name there, so inserting both failed every flush that carried both.
        var comparer = StoreKeyComparer.For(context);
        var spellings = batch
            .Select(x => x.AdapterName)
            .Distinct(StringComparer.Ordinal)
            .GroupBy(x => x, comparer)
            .ToList();
        var names = spellings.ConvertAll(x => x.Key);

        // Full entities (not a projection): existing rows may be updated in place (§5.3 read-for-update).
        var existing = await context.Set<AdapterDefinition>()
            .Where(x => names.Contains(x.Name))
            .ToListAsync(ct);

        var byName = new Dictionary<string, AdapterDefinition>(comparer);
        foreach (var definition in existing)
        {
            byName.TryAdd(definition.Name, definition);
        }

        // The IN above compares as the database does, so a stored spelling it equates with a name of the batch that the
        // comparer does not (width, for example) came back too, matching none of them. Only then can a miss be such a
        // row, and only then is it asked for by name; otherwise a miss is conclusive and costs no round trip.
        var batchNames = names.ToHashSet(comparer);
        var aliased = existing.Exists(x => !batchNames.Contains(x.Name));

        var resolved = new Dictionary<string, AdapterNames>(comparer);

        foreach (var group in spellings)
        {
            // Inserting a spelling the database holds under another one fails the unique index and drops the calls.
            var definition = byName.GetValueOrDefault(group.Key)
                ?? (aliased ? await context.Set<AdapterDefinition>().Where(x => x.Name == group.Key).FirstOrDefaultAsync(ct) : null);
            var optionsName = OptionsSpelling(registry, group, definition?.Name);

            // Non-secret config summary + group label registered at AddAdapter time; both null for ad-hoc
            // manual scopes that were never registered.
            var configSummary = registry.ResolveConfigSummary(optionsName);
            var groupLabel = registry.ResolveGroupLabel(optionsName);

            // Persist the per-adapter count cap so ExpirationCleanup (which runs on a server that may not
            // have registered this adapter) can enforce it without the in-memory registry.
            var retentionCount = registry.Resolve(optionsName).CallLogRetentionCount;

            if (definition is not null)
            {
                resolved[group.Key] = new AdapterNames(definition.Name, optionsName);

                // Lazy refresh: only touch the row once LastSeenAt is stale, so a hot adapter does not
                // write the definition on every flush.
                if (definition.LastSeenAt < now.Subtract(AdapterFlush.LastSeenStaleThreshold))
                {
                    definition.LastSeenAt = now;
                }

                // Backfill/refresh the summary — the rate limiter may have created the row first (without
                // a summary), and a redeploy can change the local config.
                if (configSummary is not null && !string.Equals(definition.ConfigSummary, configSummary, StringComparison.Ordinal))
                {
                    definition.ConfigSummary = configSummary;
                }

                // Same backfill/refresh path for the group label so a rate-limiter-created row picks it up.
                if (groupLabel is not null && !string.Equals(definition.GroupLabel, groupLabel, StringComparison.Ordinal))
                {
                    definition.GroupLabel = groupLabel;
                }

                if (retentionCount is not null && definition.CallLogRetentionCount != retentionCount)
                {
                    definition.CallLogRetentionCount = retentionCount;
                }

                continue;
            }

            context.Set<AdapterDefinition>().Add(new AdapterDefinition
            {
                Name = optionsName,
                FirstSeenAt = now,
                LastSeenAt = now,
                ConfigSummary = configSummary,
                GroupLabel = groupLabel,
                CallLogRetentionCount = retentionCount,
            });
            resolved[group.Key] = new AdapterNames(optionsName, optionsName);
        }

        return resolved;
    }

    // The spelling whose registration applies to a group of names the database holds as one: the stored definition's
    // if this process registered it, else a registered spelling of the batch (the ordinally first, so the choice does
    // not depend on the order calls arrived in), else the first spelling seen, which then resolves to the defaults.
    // Two different registrations under spellings the database equates are a host configuration error; the rule
    // above only keeps the choice stable.
    private static string OptionsSpelling(AdapterRegistry registry, IGrouping<string, string> group, string? storedName)
    {
        if (storedName is not null && registry.IsRegistered(storedName))
        {
            return storedName;
        }

        return group
            .Where(registry.IsRegistered)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault() ?? group.Key;
    }

    private static string? SerializeTags(IReadOnlyList<KeyValuePair<string, string>>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            return null;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            map[tag.Key] = tag.Value;
        }

        return JsonSerializer.Serialize(map);
    }

    private readonly record struct AdapterNames(string Stored, string Options);
}

/// <summary>
/// Non-generic tuning constants for the adapter flusher. Kept off the generic
/// <see cref="AdapterCallFlusher{TContext}"/> so a single shared value is not duplicated per closed
/// generic type (S2743).
/// </summary>
internal static class AdapterFlush
{
    /// <summary>Max records folded into a single scope + <c>SaveChanges</c>.</summary>
    internal const int BatchSize = 500;

    /// <summary>
    /// Upper bound on the shutdown drain: <c>DrainService.StopAsync</c> persists
    /// records still buffered at shutdown on <c>CancellationToken.None</c>, stopping once this budget elapses
    /// so a slow/unreachable database cannot hang host shutdown indefinitely.
    /// </summary>
    internal static readonly TimeSpan ShutdownDrainBudget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A definition's <c>LastSeenAt</c> is refreshed only once it is older than this — no per-call write.
    /// <b>INVARIANT:</b> <c>WarpConfiguration.AdapterDefinitionOrphanGrace</c> MUST stay comfortably larger
    /// than this value. An actively-used adapter's <c>LastSeenAt</c> lags reality by up to this window
    /// between refreshes; if the orphan grace were ≤ it, <c>ExpirationCleanup</c> would delete a live
    /// adapter's definition in that band and re-insert it on the next flush. If you change one, change the other.
    /// </summary>
    internal static readonly TimeSpan LastSeenStaleThreshold = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Builds the free-form <see cref="Counter"/> keys for adapter statistics. Keys are colon-delimited
/// and namespaced under <c>adapter:</c> so <c>CounterAggregator</c> (which groups by exact key) folds
/// each dimension into its own <c>Statistic</c> row, queryable per adapter / operation / group / outcome.
/// The outcome token is always the trailing segment and is never a date, so the hourly-bucket cleanup /
/// history parsing in <c>ExpirationCleanup</c> / <c>DashboardStatsService</c> never mistakes an adapter
/// key for an hourly stat.
/// </summary>
internal static class AdapterCounterKeys
{
    public const string Prefix = "adapter";

    // Reserved trailing token for the per-dimension duration SUM (ms). Rides the same key layout + Counter→
    // Statistic aggregation as the per-outcome COUNT tokens, so average latency (sum ÷ count) survives
    // AdapterCallLog deletion — the count denominator is already aggregate-backed. Never an AdapterCallOutcome
    // token, so OutcomeCounts folds it into DurationSum, not the call Total.
    public const string DurationToken = "dur";

    // Dimension marker for the latency histogram buckets. A pct key is Total-only and has the fixed shape
    // adapter:{adapter}:pct:{upperMs} — parts.Length == 4 with this marker — so TryParse (which only knows
    // Total at length 3 and op/grp at length >= 5) never folds it into the count/error StatSet.
    public const string PctMarker = "pct";

    // Marker for the hourly time-series buckets. An hourly key has the fixed shape
    // adapter:{adapter}:hist:{outcome}:{yyyy-MM-dd-HH} — its trailing segment is a date, so the generic
    // hourly-stat sweep in ExpirationCleanup prunes it at 7 days with no bespoke cleanup, and TryParse
    // (which matches only op/grp at this length) rejects it so it never pollutes the lifetime StatSet. Read
    // separately via TryParseHistory to build the per-adapter performance chart.
    public const string HistoryMarker = "hist";

    // Ascending latency-bucket upper bounds (ms); the trailing int.MaxValue is the "> 10000 ms" catch-all
    // overflow bucket. A single call increments the ONE bucket whose bound is the smallest >= its rounded
    // ms (see BucketFor); the read side walks these cumulatively to derive p90/p95/p99.
    public static readonly int[] Buckets = [5, 10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 10000, int.MaxValue];

    public static string Total(string adapter, string outcome) => $"{Prefix}:{adapter}:{outcome}";

    public static string Operation(string adapter, string operation, string outcome) => $"{Prefix}:{adapter}:op:{operation}:{outcome}";

    public static string Group(string adapter, string group, string outcome) => $"{Prefix}:{adapter}:grp:{group}:{outcome}";

    public static string Pct(string adapter, int upperMs) => $"{Prefix}:{adapter}:{PctMarker}:{upperMs.ToString(CultureInfo.InvariantCulture)}";

    public static string History(string adapter, string outcome, string hour) => $"{Prefix}:{adapter}:{HistoryMarker}:{outcome}:{hour}";

    // The hourly bucket label (UTC) a timestamp falls in — the trailing segment of a history key. Matches
    // the "yyyy-MM-dd-HH" format the job-stats history and the generic hourly-stat cleanup both use.
    public static string HourBucket(DateTime timestampUtc) => timestampUtc.ToString("yyyy-MM-dd-HH", CultureInfo.InvariantCulture);

    // The smallest bucket upper bound that is >= the rounded duration. Buckets is ascending and its last
    // entry is int.MaxValue, so First always matches (the final entry is the "> 10000 ms" catch-all).
    public static int BucketFor(int durationMs) => Buckets.First(bound => durationMs <= bound);

    // Inverse of the builders above — kept in the SAME type so the key format and its parser can never
    // drift apart (drift silently zeroes the dashboard, which drops unparseable keys). Layout:
    //   adapter:{name}:{outcome}                    → total
    //   adapter:{name}:op:{operation}:{outcome}     → per-operation
    //   adapter:{name}:grp:{group}:{outcome}        → per-group
    // Operation / group values may themselves contain ':', so the value is everything between the
    // dimension marker and the trailing outcome token.
    public static bool TryParse(string key, out AdapterCounterKey parsed)
    {
        parsed = default;

        var parts = key.Split(':');
        if (parts.Length < 3)
        {
            return false;
        }

        if (!string.Equals(parts[0], Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var adapter = parts[1];

        if (parts.Length == 3)
        {
            parsed = new AdapterCounterKey(adapter, AdapterStatDimension.Total, string.Empty, parts[^1]);

            return true;
        }

        var marker = parts[2];

        // Latency histogram buckets (adapter:{name}:pct:{upperMs}) are NOT count/error rows — they are
        // read separately via TryParsePct. Reject them here so they never pollute the count/error StatSet.
        if (string.Equals(marker, PctMarker, StringComparison.Ordinal))
        {
            return false;
        }

        var value = string.Join(':', parts[3..^1]);
        var outcome = parts[^1];

        if (parts.Length >= 5 && string.Equals(marker, "op", StringComparison.Ordinal))
        {
            parsed = new AdapterCounterKey(adapter, AdapterStatDimension.Operation, value, outcome);

            return true;
        }

        if (parts.Length >= 5 && string.Equals(marker, "grp", StringComparison.Ordinal))
        {
            parsed = new AdapterCounterKey(adapter, AdapterStatDimension.Group, value, outcome);

            return true;
        }

        return false;
    }

    // Parses a latency-histogram bucket key (adapter:{name}:pct:{upperMs}). Returns false for every other
    // key shape — the disjoint counterpart to TryParse, which rejects pct keys.
    public static bool TryParsePct(string key, out string adapter, out int upperMs)
    {
        adapter = string.Empty;
        upperMs = 0;

        var parts = key.Split(':');
        if (parts.Length != 4)
        {
            return false;
        }

        if (!string.Equals(parts[0], Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(parts[2], PctMarker, StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out upperMs))
        {
            return false;
        }

        adapter = parts[1];

        return true;
    }

    // Parses an hourly time-series bucket key (adapter:{adapter}:hist:{outcome}:{yyyy-MM-dd-HH}). Returns
    // false for every other key shape — the disjoint counterpart to TryParse, which rejects hist keys. The
    // outcome is a count outcome token (success/failed/throttled/…) or the DurationToken; the read side sums
    // them per hour into calls / errors / duration for the performance chart.
    public static bool TryParseHistory(string key, out string adapter, out string outcome, out DateTime hour)
    {
        adapter = string.Empty;
        outcome = string.Empty;
        hour = default;

        var parts = key.Split(':');
        if (parts.Length is not (5 or 6) || !string.Equals(parts[0], Prefix, StringComparison.Ordinal) || !string.Equals(parts[2], HistoryMarker, StringComparison.Ordinal))
        {
            return false;
        }

        // Legacy unmarked hourly (adapter:{a}:hist:{outcome}:{yyyy-MM-dd-HH}) OR a tiered key rolled by
        // StatisticRollup (…:{tier}:{stamp}, §8.30). Fine/daily buckets down-bin to their hour so the rolled-up
        // window past the hourly retention still charts.
        DateTime bucket;
        if (parts.Length == 6
            ? !Warp.Core.Services.MetricTiers.TryParse(parts[4], parts[5], out _, out bucket)
            : !Warp.Core.Services.MetricTiers.TryParseLegacyHourly(parts[4], out bucket))
        {
            return false;
        }

        hour = new DateTime(bucket.Year, bucket.Month, bucket.Day, bucket.Hour, 0, 0, DateTimeKind.Utc);
        adapter = parts[1];
        outcome = parts[3];

        return true;
    }

    public static string OutcomeToken(AdapterCallOutcome outcome) => outcome switch
    {
        AdapterCallOutcome.Success => "success",
        AdapterCallOutcome.Failed => "failed",
        AdapterCallOutcome.Throttled => "throttled",
        AdapterCallOutcome.CircuitOpen => "circuit_open",
        _ => "unknown",
    };

    // ---------------------------------------------------------------------------------------------------
    // Per-application key family (§8.19 multi-app observability). A DISJOINT namespace under its OWN
    // top-level prefix "adapter-app" — deliberately NOT a sub-namespace of "adapter:". The existing
    // readers filter on StartsWith("adapter:") (colon boundary) and the existing parsers gate on
    // parts[0] == "adapter" (exact first-segment equality); "adapter-app:…" satisfies NEITHER, so old code
    // (including an old-version deployment on the shared table) provably ignores these keys and can never
    // mis-attribute them. Additive only: the app-agnostic keys above are still written byte-for-byte.
    // Layout (application + adapter are colon-free — application is a low-cardinality config identity,
    // adapter names are colon-free by the same contract as the app-agnostic keys):
    //   adapter-app:{app}:{adapter}:{outcome}                       → per-app total (count / dur)
    //   adapter-app:{app}:{adapter}:hist:{outcome}:{yyyy-MM-dd-HH}  → per-app hourly history
    public const string AppPrefix = "adapter-app";

    public static string AppTotal(string application, string adapter, string outcome) => $"{AppPrefix}:{SanitizeApplication(application)}:{adapter}:{outcome}";

    public static string AppHistory(string application, string adapter, string outcome, string hour) => $"{AppPrefix}:{SanitizeApplication(application)}:{adapter}:{HistoryMarker}:{outcome}:{hour}";

    // Replaces any stray ':' with '-' so the application segment is GUARANTEED colon-free and the
    // colon-delimited key parses unambiguously (mirrors Services.JobStatsKeys.Sanitize). The adapter name is
    // validated colon-free at registration, so the application is the only gap; sanitizing it here keeps the
    // write side and TryParseApp/TryParseAppHistory in agreement, so a colon-bearing ApplicationName is
    // never silently dropped by the parser. Public so the read side (AdapterQueryService) applies the SAME
    // transform before building its prefix filter — write and read provably agree, no drift.
    public static string SanitizeApplication(string value) => value.Replace(':', '-');

    // Parses a per-app total key (adapter-app:{app}:{adapter}:{outcome}). Returns false for every other
    // shape, including the per-app history keys (length 6) and every app-agnostic "adapter:" key.
    public static bool TryParseApp(string key, out string application, out string adapter, out string outcome)
    {
        application = string.Empty;
        adapter = string.Empty;
        outcome = string.Empty;

        var parts = key.Split(':');
        if (parts.Length != 4)
        {
            return false;
        }

        if (!string.Equals(parts[0], AppPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        // A per-app history key collapses to length 6, never 4 — but guard against a marker landing in the
        // adapter slot so an "app:hist" mis-shape can't masquerade as a total.
        if (string.Equals(parts[2], HistoryMarker, StringComparison.Ordinal))
        {
            return false;
        }

        application = parts[1];
        adapter = parts[2];
        outcome = parts[3];

        return true;
    }

    // Parses a per-app hourly history key (adapter-app:{app}:{adapter}:hist:{outcome}:{yyyy-MM-dd-HH}).
    // Returns false for every other shape — the disjoint counterpart to TryParseApp.
    public static bool TryParseAppHistory(string key, out string application, out string adapter, out string outcome, out DateTime hour)
    {
        application = string.Empty;
        adapter = string.Empty;
        outcome = string.Empty;
        hour = default;

        var parts = key.Split(':');
        if (parts.Length != 6)
        {
            return false;
        }

        if (!string.Equals(parts[0], AppPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(parts[3], HistoryMarker, StringComparison.Ordinal))
        {
            return false;
        }

        if (!DateTime.TryParseExact(parts[5], "yyyy-MM-dd-HH", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out hour))
        {
            return false;
        }

        application = parts[1];
        adapter = parts[2];
        outcome = parts[4];

        return true;
    }
}

/// <summary>The stat dimension a parsed adapter <see cref="Counter"/> key belongs to.</summary>
internal enum AdapterStatDimension
{
    Total = 1,
    Operation = 2,
    Group = 3,
}

/// <summary>The parsed components of an adapter <see cref="Counter"/> / <see cref="Statistic"/> key.</summary>
internal readonly record struct AdapterCounterKey(string Adapter, AdapterStatDimension Dimension, string Value, string Outcome);
