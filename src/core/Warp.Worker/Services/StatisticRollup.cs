using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Logging;
using Warp.Core.Services;

namespace Warp.Worker.Services;

/// <summary>
/// Downsamples time-bucketed <see cref="Statistic"/> rows across the metrics retention tiers (§8.30) — fine
/// (5-min) → hourly → daily — summing each expiring bucket into its coarser parent before deleting it, then
/// deleting daily buckets past their retention. Replaces the old delete-only hourly prune (which dropped detail
/// instead of rolling it up). Family-agnostic: it keys purely on the trailing <c>:{marker}:{stamp}</c> (or a
/// legacy unmarked <c>:{yyyy-MM-dd-HH}</c>), so every hist/pcth family rolls with one implementation and all
/// pre-3.10 hourly rows migrate to the marked scheme automatically. Lifetime totals, lifetime <c>pct</c>, and
/// the <c>qbacklog</c> gauge have no parseable tier suffix and are left untouched.
/// <para>
/// Sums-then-deletes inside the task's lock transaction (§2.3), so a crash mid-run can't double count — the
/// source rows are gone once their value lands in the parent. Retention ordering guarantees fine → hourly and
/// hourly → daily sources are disjoint from their targets (fine retention ≪ hourly retention ≪ daily).
/// </para>
/// </summary>
internal sealed class StatisticRollup<TContext> : IServerTask
    where TContext : DbContext
{
    // Cap on the rows ONE tick may roll, for the reason recorded against
    // CounterAggregator.MaxBatchesPerTick (§6.2.1): LocksWithTransaction defaults to true, so the task
    // host wraps the whole of ExecuteAsync in one transaction and an unbounded pass holds it open until
    // the work runs out. An open transaction pins the vacuum horizon, and the job table takes two
    // non-HOT updates per job, so nothing it orphans can be reclaimed for as long as the pass runs.
    //
    // The write is what costs: a 300,000-key ExecuteDeleteAsync measured 3,280 ms / 313,962 buffers,
    // against 116 ms for the scan that feeds it (500,000 rows, PostgreSQL 18). The worst tick is the
    // first after upgrading, when every legacy unmarked hourly key rolls to daily at once, or any tick
    // after rollup has been disabled past the hourly window. Bounding it keeps a tick short and lets a
    // backlog drain across consecutive ticks via RerunImmediately. Do NOT remove this cap to
    // "catch up faster" — that is precisely the change that caused the incident.
    private const int MaxRollupRowsPerTick = 20_000;

    private readonly DbContext _context;
    private readonly WarpServerConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<StatisticRollup<TContext>> _logger;
    private readonly IDatabaseExceptionClassifier? _classifier;

    // Targets refused this pass, published to DroppedRecordCounters from OnCommittedAsync: a pass that rolls back
    // keeps its source rows, so it dropped nothing.
    private long _refused;

    public StatisticRollup(
        IWarpServerContext serverContext,
        IOptions<WarpServerConfiguration> configuration,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider timeProvider)
        : this(serverContext, configuration, timeProvider, NullLogger<StatisticRollup<TContext>>.Instance)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="StatisticRollup{TContext}"/> class.</summary>
    /// <param name="serverContext">The server context the pass runs on.</param>
    /// <param name="configuration">Server configuration.</param>
    /// <param name="timeProvider">The database clock.</param>
    /// <param name="logger">Logs a pass whose targets had to be folded apart.</param>
    /// <param name="classifier">
    /// The provider's classifier. Without one a failed save is never refolded: the pass fails and is retried, as
    /// before the fallback existed.
    /// </param>
    public StatisticRollup(
        IWarpServerContext serverContext,
        IOptions<WarpServerConfiguration> configuration,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider timeProvider,
        ILogger<StatisticRollup<TContext>> logger,
        IDatabaseExceptionClassifier? classifier = null)
    {
        _context = serverContext.Context;
        _configuration = configuration.Value;
        _timeProvider = timeProvider;
        _logger = logger;
        _classifier = classifier;
    }

    public string Name => "RollupStatistics";

    public string? LockKey => "warp:stat-rollup";

    public TimeSpan? DefaultInterval => _configuration.StatisticRollupInterval;

    // Re-run back-to-back while a backlog remains. The scheduler re-runs only when ExecuteAsync
    // returned a message, and this returns null when it rolled nothing, so an idle rollup does not spin.
    public bool RerunImmediately => true;

    public bool LogOnSuccess => false;

    // Targets refused by this pass and not yet published, which happens only once the pass has committed.
    internal long UnpublishedDrops => Interlocked.Read(ref _refused);

    public async Task<string?> ExecuteAsync(CancellationToken ct)
    {
        // A pass that failed published nothing; its count must not ride along with a later one.
        Interlocked.Exchange(ref _refused, 0);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var fineCutoff = now - _configuration.FineResolutionRetention;
        var hourlyCutoff = now - _configuration.HourlyStatisticsRetention;
        var dailyCutoff = _configuration.DailyStatisticsRetention is { } daily ? now - daily : (DateTime?)null;
        var fineMinutes = _configuration.FineResolutionMinutes;

        // Only bucketed keys carry a ':'; the coarse SQL filter narrows before the in-memory tier parse.
        var rows = await _context.Set<Statistic>()
            .Where(x => EF.Functions.Like(x.Key, "%:%"))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(ct);

        // Targets are matched as the database compares keys (StoreKeyComparer): on SQL Server two fine rows whose keys
        // differ only in case roll into ONE hourly row, and inserting both spellings failed the tick on every run.
        var keyComparer = StoreKeyComparer.For(_context);
        var additions = new Dictionary<string, long>(keyComparer);
        var deletions = new List<string>();
        var fineTargets = new HashSet<string>(keyComparer);

        // Pass 1 — fine → hourly. Sum each stale fine bucket into its hourly parent and record which hourly keys
        // received a contribution this tick.
        foreach (var row in rows)
        {
            if (deletions.Count >= MaxRollupRowsPerTick)
            {
                break;
            }

            if (MetricTiers.TryClassifyKey(row.Key, out var baseKey, out var tier, out var bucketStart)
                && tier == MetricTier.Fine
                && bucketStart < fineCutoff)
            {
                var target = baseKey + MetricTiers.Suffix(MetricTier.Hourly, bucketStart, fineMinutes);
                additions[target] = additions.GetValueOrDefault(target) + row.Value;
                fineTargets.Add(target);
                deletions.Add(row.Key);
            }
        }

        // The second pass rolls hourly buckets into daily and prunes daily. When an hourly bucket also received
        // a fine contribution this tick, the rollup leaves it in place instead of rolling it, so the just-added
        // fine value is never lost. That bucket rolls on the next tick with the full value included. The
        // deferral only matters when rollup was disabled past the hourly window; otherwise the deferred set is
        // empty. A naive guard that just dropped the colliding target here would silently discard the fine value.
        foreach (var row in rows)
        {
            // Sharing the budget with pass 1 is what bounds the tick. A fine row deferred by the cap
            // whose hourly parent pass 2 then rolls away is not lost: it simply re-creates that hourly
            // key next tick with its own value and rolls on the tick after. The value is preserved
            // either way, which is the invariant that makes capping safe here.
            if (deletions.Count >= MaxRollupRowsPerTick)
            {
                break;
            }

            if (!MetricTiers.TryClassifyKey(row.Key, out var baseKey, out var tier, out var bucketStart))
            {
                continue;
            }

            if (tier == MetricTier.Hourly && bucketStart < hourlyCutoff)
            {
                if (fineTargets.Contains(row.Key))
                {
                    continue;
                }

                // If the daily parent is itself already past the daily retention, prune the hourly directly
                // rather than roll it into a daily row that is being deleted this same pass — that would put the
                // daily key in both additions and deletions (update-then-delete → DbUpdateConcurrencyException,
                // and the hourly value is past daily retention anyway, so pruning it is correct).
                var dayStart = MetricTiers.BucketStart(MetricTier.Daily, bucketStart, fineMinutes);
                if (dailyCutoff is { } hourlyDailyCutoff && dayStart < hourlyDailyCutoff)
                {
                    deletions.Add(row.Key);
                }
                else
                {
                    var target = baseKey + MetricTiers.Suffix(MetricTier.Daily, bucketStart, fineMinutes);
                    additions[target] = additions.GetValueOrDefault(target) + row.Value;
                    deletions.Add(row.Key);
                }
            }
            else if (tier == MetricTier.Daily && dailyCutoff is { } dc && bucketStart < dc)
            {
                deletions.Add(row.Key);
            }
        }

        if (additions.Count == 0 && deletions.Count == 0)
        {
            return null;
        }

        await StatisticFold.StageAsync(_context, additions, ct);

        if (deletions.Count > 0)
        {
            await _context.Set<Statistic>()
                .Where(x => deletions.Contains(x.Key))
                .ExecuteDeleteAsync(ct);
        }

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsCollision(ex) && StatisticFold.CanRefold(_context))
        {
            // A target the comparer did not match (SQL Server equates more spellings than case and trailing spaces).
            // The sources are already deleted in this transaction; folding the new targets apart lands their values
            // instead of failing this pass, and every later one, again. Any other failure fails the pass whole.
            _context.ChangeTracker.Clear();
            var refused = await StatisticFold.RefoldAsync(_context, additions, IsCollision, ct);
            _refused += refused;

            // Neither the keys nor the database's message: keys can carry values a client sent (§1.2).
            _logger.LogWarning(
                "Statistic rollup folded the new buckets of {Count} apart because its save failed ({Error}); {Refused} were still refused and their values dropped.",
                additions.Count,
                ex.InnerException?.GetType().Name ?? ex.GetType().Name,
                refused);
        }

        return $"Rolled {additions.Count} bucket(s), removed {deletions.Count} source row(s)";
    }

    public Task OnCommittedAsync(CancellationToken ct)
    {
        DroppedRecordCounters.Track(DropPipeline.Statistics, Interlocked.Exchange(ref _refused, 0));

        return Task.CompletedTask;
    }

    private bool IsCollision(DbUpdateException ex) => _classifier?.IsUniqueConstraintViolation(ex) == true;
}
