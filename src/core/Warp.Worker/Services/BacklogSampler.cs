using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Core.Observability;
using Warp.Core.Services;

namespace Warp.Worker.Services;

/// <summary>
/// Periodically samples per-queue backlog — the count of eligible (<see cref="State.Enqueued"/>,
/// <c>ScheduleTime &lt;= now</c>) jobs and the age of the oldest — and publishes it as the always-on
/// <c>warp.job.queue.depth</c> / <c>warp.job.queue.oldest_age_seconds</c> gauges (§8.26). Off the worker hot
/// path (§0.2/§6.1): one grouped read per tick on the server context. Under a DB-writing
/// <see cref="WarpConfiguration.JobMetricsSink"/> (<c>Database</c>/<c>Both</c>) it also upserts a per-queue
/// backlog <see cref="Statistic"/> the dashboard reads (a gauge — overwritten each tick, never a
/// <c>Counter</c>, so the aggregator never doubles it); under <c>Otel</c> the gauges carry it and no rows are
/// written. The grouped query is served by the existing <c>{Kind, CurrentState, Queue, ScheduleTime}</c> index.
/// </summary>
internal sealed class BacklogSampler<TContext> : IServerTask
    where TContext : DbContext
{
    private readonly DbContext _context;
    private readonly TimeProvider _time;
    private readonly WarpServerConfiguration _configuration;

    public BacklogSampler(
        IWarpServerContext serverContext,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider time,
        IOptions<WarpServerConfiguration> configuration)
    {
        _context = serverContext.Context;
        _time = time;
        _configuration = configuration.Value;
    }

    public string Name => "BacklogSampler";

    public string? LockKey => "warp:backlog-sample";

    public TimeSpan? DefaultInterval => _configuration.BacklogSampleInterval;

    public bool RerunImmediately => false;

    public bool LogOnSuccess => false;

    public async Task<string?> ExecuteAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        var backlog = await _context.Set<Job>()
            .Where(x => x.Kind == JobKind.Job)
            .Where(x => x.CurrentState == State.Enqueued)
            .Where(x => x.ScheduleTime <= now)
            .GroupBy(x => x.Queue)
            .Select(g => new BacklogRow(g.Key, g.LongCount(), g.Min(x => x.ScheduleTime)))
            .ToListAsync(ct);

        var samples = backlog
            .ConvertAll(b => new BacklogSample(b.Queue, b.Depth, Math.Max(0, (now - b.Oldest).TotalSeconds)));

        // Always-on: publish the gauge snapshot regardless of sink (empty ⇒ gauges report nothing this tick).
        WarpTelemetry.SetBacklogSnapshot(samples);

        if (_configuration.JobMetricsSink is RecordingSink.Database or RecordingSink.Both)
        {
            await UpsertBacklogStatisticsAsync(samples, ct);
        }

        return backlog.Count > 0 ? $"Sampled backlog for {backlog.Count} queue(s)" : null;
    }

    // Upserts the point-in-time backlog Statistic rows the dashboard reads (queue-global — backlog is not
    // application-attributable, §8.23). Zeroes previously-recorded queues absent from this tick (drained to
    // empty) so the dashboard shows 0, not a stale depth, then overwrites the present queues. Never writes
    // Counter rows under the qbacklog prefix, so CounterAggregator leaves it alone.
    private async Task UpsertBacklogStatisticsAsync(IReadOnlyList<BacklogSample> samples, CancellationToken ct)
    {
        var stored = await _context.Set<Statistic>()
            .Where(x => x.Key.StartsWith(QueueBacklogKeys.Prefix + ":"))
            .ToListAsync(ct);

        // Matched as the database compares keys (StoreKeyComparer). The GROUP BY above groups queue names by the
        // database's collation too, so on SQL Server a queue whose stored key was spelled in one case can come back
        // in another. An ordinal map missed the stored row, inserted a second spelling of its key and failed the save.
        var existing = new Dictionary<string, Statistic>(StoreKeyComparer.For(_context));

        // A drained queue's backlog is 0, not its last non-zero reading — reset everything, then set present.
        foreach (var stat in stored)
        {
            stat.Value = 0;
            existing.TryAdd(stat.Key, stat);
        }

        // A key the comparer misses can still be one the database holds under another spelling (width, for example),
        // and inserting it would fail the save and every queue's sample. Such a row was read above and matches none of
        // the samples' keys; only when one like that exists is a miss asked for by key, else a miss costs no round trip.
        var sampled = samples
            .Select(x => QueueBacklogKeys.Sanitize(x.Queue))
            .SelectMany(x => new[] { QueueBacklogKeys.Total(x, QueueBacklogKeys.DepthToken), QueueBacklogKeys.Total(x, QueueBacklogKeys.OldestAgeToken) })
            .ToHashSet(StoreKeyComparer.For(_context));
        var aliased = stored.Exists(x => !sampled.Contains(x.Key));

        foreach (var sample in samples)
        {
            var queue = QueueBacklogKeys.Sanitize(sample.Queue);
            await SetStatisticAsync(existing, QueueBacklogKeys.Total(queue, QueueBacklogKeys.DepthToken), sample.Depth, aliased, ct);
            await SetStatisticAsync(existing, QueueBacklogKeys.Total(queue, QueueBacklogKeys.OldestAgeToken), (long)sample.OldestAgeSeconds, aliased, ct);
        }

        await _context.SaveChangesAsync(ct);
    }

    private async Task SetStatisticAsync(Dictionary<string, Statistic> existing, string key, long value, bool aliased, CancellationToken ct)
    {
        var stat = existing.GetValueOrDefault(key)
            ?? (aliased ? await _context.Set<Statistic>().Where(x => x.Key == key).FirstOrDefaultAsync(ct) : null);
        if (stat is not null)
        {
            stat.Value = value;

            return;
        }

        var added = new Statistic { Key = key, Value = value };
        existing[key] = added;
        _context.Set<Statistic>().Add(added);
    }

    private sealed record BacklogRow(string Queue, long Depth, DateTime Oldest);
}
