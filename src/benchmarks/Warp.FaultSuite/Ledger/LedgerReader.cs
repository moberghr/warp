using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;

namespace Warp.FaultSuite.Ledger;

/// <summary>
/// Reads the ledger's view of Warp's tables through any context whose model holds Warp's entities. It reads
/// through EF and Warp's public entity types only, never Warp's own queries, so the check stays independent of
/// the code it checks. Read it once every process has stopped: counters are summed over <see cref="Counter"/>
/// and <see cref="Statistic"/> rows together, which is exact only while nothing folds one into the other.
/// </summary>
public static class LedgerReader
{
    public static async Task<LedgerSnapshot> ReadAsync(DbContext context, CancellationToken cancellationToken = default)
    {
        var jobs = await context.Set<Job>()
            .AsNoTracking()
            .Select(x =>
                new JobRow(x.Id, x.Kind, x.CurrentState, x.RunId, x.CurrentWorkerId, x.LastKeepAlive, x.CancellationMode))
            .ToListAsync(cancellationToken);

        // Handler log lines and progress rows say nothing about outcomes and can be many.
        var logs = await context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.EventType != LedgerEventTypes.Log)
            .Where(x => x.EventType != LedgerEventTypes.Progress)
            .Select(x =>
                new LogRow(x.JobId, x.EventType, x.Timestamp, x.WorkerId, x.Message == LedgerEventTypes.StopHandBackMessage))
            .ToListAsync(cancellationToken);

        var keys = LedgerStatKeys.All;
        var counters = await context.Set<Counter>()
            .AsNoTracking()
            .Where(x => keys.Contains(x.Key))
            .Select(x =>
                new { x.Key, Value = (long)x.Value })
            .ToListAsync(cancellationToken);
        var statistics = await context.Set<Statistic>()
            .AsNoTracking()
            .Where(x => keys.Contains(x.Key))
            .Select(x =>
                new { x.Key, x.Value })
            .ToListAsync(cancellationToken);

        var stats = counters
            .Concat(statistics)
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Sum(y => y.Value), StringComparer.Ordinal);

        return new LedgerSnapshot(jobs, logs, stats);
    }
}
