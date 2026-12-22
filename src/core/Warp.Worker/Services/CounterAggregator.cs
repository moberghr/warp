using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Logging;

namespace Warp.Worker.Services;

/// <summary>
/// Aggregates write-optimised <c>Counter</c> rows into the read-optimised <c>Statistic</c>
/// table. Counter writes happen on the hot path (every completed / failed job); this task
/// folds them into the Statistic totals on a short interval and clears the Counter rows.
/// </summary>
internal sealed class CounterAggregator<TContext> : IServerTask
    where TContext : DbContext
{
    private readonly DbContext _context;
    private readonly WarpServerConfiguration _configuration;
    private readonly ILogger<CounterAggregator<TContext>> _logger;
    private readonly IDatabaseExceptionClassifier? _classifier;

    // Keys refused this pass, published to DroppedRecordCounters from OnCommittedAsync: a pass that rolls back
    // keeps its counters, so it dropped nothing.
    private long _refused;

    public CounterAggregator(
        IWarpServerContext serverContext,
        IOptions<WarpServerConfiguration> configuration)
        : this(serverContext, configuration, NullLogger<CounterAggregator<TContext>>.Instance)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="CounterAggregator{TContext}"/> class.</summary>
    /// <param name="serverContext">The server context the pass runs on.</param>
    /// <param name="configuration">Server configuration.</param>
    /// <param name="logger">Logs a batch that had to be folded key by key.</param>
    /// <param name="classifier">
    /// The provider's classifier. Without one a failed batch save is never refolded: the pass fails and is retried,
    /// as before the fallback existed.
    /// </param>
    public CounterAggregator(
        IWarpServerContext serverContext,
        IOptions<WarpServerConfiguration> configuration,
        ILogger<CounterAggregator<TContext>> logger,
        IDatabaseExceptionClassifier? classifier = null)
    {
        _context = serverContext.Context;
        _configuration = configuration.Value;
        _logger = logger;
        _classifier = classifier;
    }

    public string Name => "AggregateCounters";

    public string? LockKey => "warp:counter-aggregation";

    public TimeSpan? DefaultInterval => _configuration.CounterAggregationInterval;

    // Re-run back-to-back while there is still a backlog. MaxBatchesPerTick caps how much ONE tick
    // drains, so without this a backlog would only shrink by that cap once per CounterAggregationInterval
    // (a minute by default) and could never catch up with a busy worker pool.
    public bool RerunImmediately => true;

    // Re-ticking means this runs far more often than its interval, and every logged run costs a
    // ServerTask UPDATE plus a ServerLog INSERT. ExpirationCleanup sizes ServerLog retention as
    // "300 runs" from the interval, so logging each drain would both amplify writes and blow that
    // estimate. Same stance as the other high-frequency metrics tasks (Heartbeat, BacklogSampler,
    // SloEvaluator, StatisticRollup) — a failure still logs.
    public bool LogOnSuccess => false;

    public async Task<string?> ExecuteAsync(CancellationToken ct)
    {
        var count = await AggregateCountersAsync(ct);

        return count > 0 ? $"Aggregated {count} counter rows" : null;
    }

    public Task OnCommittedAsync(CancellationToken ct)
    {
        DroppedRecordCounters.Track(DropPipeline.Statistics, Interlocked.Exchange(ref _refused, 0));

        return Task.CompletedTask;
    }

    // Distinct-key IN-list for the Statistic pre-load stays well under the SQL Server 2100-parameter limit,
    // and each batch's in-memory footprint is bounded regardless of how large the backlog grew.
    private const int AggregationBatchSize = 1000;

    // Hard cap on how much one tick drains, and the reason this task is not allowed to "just finish".
    //
    // LocksWithTransaction defaults to true (§2.16), so the task host wraps the WHOLE of ExecuteAsync in
    // one transaction and every per-batch SaveChangesAsync below only FLUSHES — nothing commits until
    // ExecuteAsync returns. An unbounded drain therefore holds a single transaction open for as long as it
    // takes to empty the table. Measured on a 500k-job backlog (~20 Counter rows per job, 4.3M rows): one
    // transaction open for 51 minutes.
    //
    // A transaction that old pins the vacuum horizon for the entire database — autovacuum cannot reclaim
    // any tuple newer than its snapshot. The job table meanwhile takes two updates per job and gets ZERO
    // HOT updates (CurrentState is part of the worker's fetch index, so every state transition writes new
    // index entries and orphans the old ones), which measured 43% dead tuples that vacuum was not allowed
    // to remove. The worker's claim scan — ORDER BY queue, schedule_time ... FOR UPDATE SKIP LOCKED — then
    // walks an index range that is mostly corpses, and degraded from 3.3ms to 253ms per claim, collapsing
    // throughput from 567 to 27 jobs/sec. The aggregator running longer made the bloat worse, which made
    // the aggregator slower: the backlog was self-reinforcing.
    //
    // Bounding the slice keeps each transaction short (~1s) so vacuum stays unblocked; a large backlog
    // simply drains over consecutive ticks via RerunImmediately. Do NOT remove this cap to "drain faster".
    private const int MaxBatchesPerTick = 20;

    // Keys refused by this pass and not yet published, which happens only once the pass has committed.
    internal long UnpublishedDrops => Interlocked.Read(ref _refused);

    internal async Task<int> AggregateCountersAsync(CancellationToken ct)
    {
        // A pass that failed published nothing; its count must not ride along with a later one.
        Interlocked.Exchange(ref _refused, 0);
        var total = 0;

        // Drain in id-ordered batches instead of materialising the ENTIRE Counter table at once: under a
        // high write-volume backlog (hot adapters write many counters per call) the table can hold hundreds
        // of thousands of rows between ticks. Each batch folds its counters into the Statistic totals and
        // deletes them in one transaction — additive and atomic per batch, so the next batch reads what
        // remains and a mid-drain failure only re-processes an uncommitted batch.
        for (var drained = 0; drained < MaxBatchesPerTick; drained++)
        {
            var batch = await _context.Set<Counter>()
                .AsNoTracking()
                .OrderBy(x => x.Id)
                .Take(AggregationBatchSize)
                .ToListAsync(ct);

            if (batch.Count == 0)
            {
                break;
            }

            // Keys are folded as the database compares them (StoreKeyComparer): on SQL Server "TypeError" and
            // "typeerror" are one primary key, and inserting both failed the save. A key's first spelling is kept.
            var sums = StatisticFold.Sum(_context, batch, x => x.Key, x => (long)x.Value);

            // One query for every existing Statistic in this batch instead of a FindAsync per distinct key
            // (the old N+1 that, at adapter cardinality, meant thousands of round-trips per tick).
            await StatisticFold.StageAsync(_context, sums, ct);

            try
            {
                await _context.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsCollision(ex) && StatisticFold.CanRefold(_context))
            {
                // A key the comparer did not match: the database equates more spellings than case and trailing
                // spaces. Retrying the batch whole would fail on every tick and hold back every counter behind it, so
                // its new keys are folded apart instead. Any other failure fails the pass, which rolls back whole.
                _context.ChangeTracker.Clear();
                await FoldKeyByKeyAsync(batch, sums, ex, ct);
            }

            // The batch's counters go either way (a key still refused on its own would fail every later tick too), in
            // one statement with the ids as one parameter: removed through the change tracker, each was a DELETE of
            // its own.
            var ids = batch.ConvertAll(x => x.Id);
            var deleted = await _context.Set<Counter>()
                .Where(x => EF.Parameter(ids).Contains(x.Id))
                .ExecuteDeleteAsync(ct);

            // Fewer rows than were read: another pass (two overlapping after a lease takeover) drained some of them
            // and folded them too. The tracked delete failed the save there; this fails the pass the same way, so its
            // transaction rolls back and nothing is counted twice. Ids are the rows read, refold or not.
            if (deleted != batch.Count)
            {
                throw new DbUpdateConcurrencyException($"Counter aggregation read {batch.Count} counter row(s) but deleted {deleted}: another pass drained them.");
            }

            total += batch.Count;

            // Drop the batch's Statistic entities from the tracker. They are already flushed, and holding every
            // Statistic drained this tick would make change detection on each subsequent SaveChanges proportional
            // to everything drained before it.
            _context.ChangeTracker.Clear();
        }

        return total;
    }

    private async Task FoldKeyByKeyAsync(List<Counter> batch, Dictionary<string, long> sums, DbUpdateException error, CancellationToken ct)
    {
        var refused = await StatisticFold.RefoldAsync(_context, sums, IsCollision, ct);
        _refused += refused;

        // Neither the keys nor the database's message: both can carry values a client sent (§1.2).
        _logger.LogWarning(
            "Counter aggregation folded a batch of {Count} counter rows key by key because its save failed ({Error}); {Refused} key(s) were still refused and their counts dropped.",
            batch.Count,
            error.InnerException?.GetType().Name ?? error.GetType().Name,
            refused);
    }

    private bool IsCollision(DbUpdateException ex) => _classifier?.IsUniqueConstraintViolation(ex) == true;
}
