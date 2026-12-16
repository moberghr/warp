using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Warp.Core.CircuitBreaker;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;

namespace Warp.Core.Services;

// Lanes and badges (§8.35): who executes each job type (jobstat-app execution counters, which survive job cleanup)
// and the cheap per-node badges. Read once per window and cached with it.
public sealed partial class TopologyQueryService<TContext>
{
    // Executions per (dimension, sanitized type/handler) per executing application, in [from, to). The tiered stamps
    // start with the date, so a Contains on each date the window touches keeps the read to those buckets.
    private async Task<Dictionary<(string Dimension, string Id), IReadOnlyDictionary<string, long>>> LoadExecutors(DateTime from, DateTime to, StoreKeySpellings spellings, CancellationToken ct)
    {
        var prefix = $"{JobStatsKeys.AppPrefix}:";
        var histMarker = $":{JobStatsKeys.HistoryMarker}:";
        var rows = new List<(string Key, long Value)>();
        for (var day = from.Date; day < to; day = day.AddDays(1))
        {
            var date = $":{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
            var aggregated = await _context.Set<Statistic>()
                .AsNoTracking()
                .Where(x => x.Key.StartsWith(prefix))
                .Where(x => x.Key.Contains(histMarker))
                .Where(x => x.Key.Contains(date))
                .Select(x =>
                    new { x.Key, x.Value })
                .ToListAsync(ct);
            var pending = await _context.Set<Counter>()
                .AsNoTracking()
                .Where(x => x.Key.StartsWith(prefix))
                .Where(x => x.Key.Contains(histMarker))
                .Where(x => x.Key.Contains(date))
                .GroupBy(x => x.Key)
                .Select(x =>
                    new { x.Key, Value = x.Sum(y => (long)y.Value) })
                .ToListAsync(ct);
            rows.AddRange(aggregated.Select(x => (x.Key, x.Value)));
            rows.AddRange(pending.Select(x => (x.Key, x.Value)));
        }

        var executors = new Dictionary<(string Dimension, string Id), Dictionary<string, long>>();
        foreach (var (key, value) in rows)
        {
            if (!JobStatsKeys.TryParseAppHistory(key, out var application, out var dimension, out var id, out var token, out _, out var bucket)
                || bucket < from
                || bucket >= to
                || !(string.Equals(token, JobStatsKeys.SucceededToken, StringComparison.Ordinal) || string.Equals(token, JobStatsKeys.FailedToken, StringComparison.Ordinal)))
            {
                continue;
            }

            // The jobstat id is the stored type name with its assembly version; nodes are keyed without it.
            var type = spellings.Of(TopologyPostProcess.ExecutorDimension(dimension), TopologyGraphBuilder.NormalizeTypeName(id));
            application = spellings.Of(StoreKeyDimension.Application, application);
            if (!executors.TryGetValue((dimension, type), out var applications))
            {
                applications = new Dictionary<string, long>(StringComparer.Ordinal);
                executors[(dimension, type)] = applications;
            }

            applications[application] = applications.GetValueOrDefault(application) + value;
        }

        return executors.ToDictionary(x => x.Key, x => (IReadOnlyDictionary<string, long>)x.Value);
    }

    private async Task<TopologyBadgeData> LoadBadges(IReadOnlyList<TopologyNodeModel> nodes, CancellationToken ct)
    {
        var definitions = await _context.Set<SloDefinition>()
            .AsNoTracking()
            .Where(x => x.Enabled)
            .Select(x =>
                new { x.Id, x.Kind, x.Dimension, x.Application })
            .ToListAsync(ct);
        var definitionIds = definitions.ConvertAll(x => x.Id);
        var states = await _context.Set<SloEvaluation>()
            .AsNoTracking()
            .Where(x => EF.Parameter(definitionIds).Contains(x.SloDefinitionId))
            .Select(x =>
                new { x.SloDefinitionId, x.State })
            .ToDictionaryAsync(x => x.SloDefinitionId, x => x.State, ct);

        var breakers = await _context.Set<CircuitBreakerState>()
            .AsNoTracking()
            .Where(x => x.State != CircuitState.Closed)
            .Select(x => x.GroupKey)
            .ToListAsync(ct);

        var issues = await _context.Set<ErrorGroup>()
            .AsNoTracking()
            .Where(x => x.Status == ErrorGroupStatus.Unresolved)
            .GroupBy(x => new { x.Source, x.Culprit })
            .Select(x =>
                new { x.Key.Source, x.Key.Culprit, Count = x.LongCount() })
            .ToListAsync(ct);

        var queues = nodes
            .SelectMany(x => x.Queues)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var backlogKeys = queues.ConvertAll(x => QueueBacklogKeys.Total(QueueBacklogKeys.Sanitize(x), QueueBacklogKeys.DepthToken));
        var depthRows = await _context.Set<Statistic>()
            .AsNoTracking()
            .Where(x => EF.Parameter(backlogKeys).Contains(x.Key))
            .Select(x =>
                new { x.Key, x.Value })
            .ToListAsync(ct);

        // The IN above matches as the database compares keys, and on SQL Server the sampler keeps the stored key's
        // spelling of a queue name, which need not be the node's. Look the rows up the same way.
        var depths = new Dictionary<string, long>(StoreKeyComparer.For(_context));
        foreach (var row in depthRows)
        {
            depths[row.Key] = depths.GetValueOrDefault(row.Key) + row.Value;
        }

        // An objective not evaluated yet has no state to show.
        var slos = definitions
            .Where(x => states.ContainsKey(x.Id))
            .Select(x => (x.Kind, x.Dimension, x.Application, states[x.Id]))
            .ToList();

        return new TopologyBadgeData
        {
            KeyComparer = StoreKeyComparer.For(_context),
            Slos = slos,
            OpenBreakers = breakers.ToHashSet(StringComparer.Ordinal),
            Issues = issues
                .GroupBy(x => (x.Source, x.Culprit))
                .ToDictionary(x => x.Key, x => x.Sum(y => y.Count)),
            Backlog = queues
                .Where(x => depths.ContainsKey(QueueBacklogKeys.Total(QueueBacklogKeys.Sanitize(x), QueueBacklogKeys.DepthToken)))
                .ToDictionary(x => x, x => depths[QueueBacklogKeys.Total(QueueBacklogKeys.Sanitize(x), QueueBacklogKeys.DepthToken)], StringComparer.Ordinal),
        };
    }
}
