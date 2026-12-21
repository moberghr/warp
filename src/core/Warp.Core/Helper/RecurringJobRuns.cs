using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;

namespace Warp.Core.Helper;

// One run of a recurring job is alive at a time. Every place that starts a run (the scheduler and the
// manual trigger) asks this first, and claims the definition's Version in the same save, so two that
// read "nothing alive" at once cannot both commit a run.
internal static class RecurringJobRuns
{
    // Every run of a definition, not just the newest log row: a manual trigger or a skip row written
    // after an older run must not hide it. Scheduled is a run waiting for a delayed retry or a limit.
    // Two reads, the state decided in memory (rule 6.11's lesson): the definitions' job ids through the
    // RecurringJobId index (the history keeps about 100 rows each), then those jobs' states by primary
    // key alone. With the states in SQL, PostgreSQL read every alive job in the table through the job
    // state index instead (measured: 50,200 rows for a backlog of 50,000, as one join and as two steps
    // alike). Each list goes as ONE collection parameter, so a pass over many due definitions is two
    // round trips, whatever their number.
    public static async Task<HashSet<int>> WithARunAliveAsync(DbContext context, int[] recurringJobIds, CancellationToken ct)
    {
        if (recurringJobIds.Length == 0)
        {
            return [];
        }

        var runs = await context.Set<RecurringJobLog>()
            .Where(x => EF.Parameter(recurringJobIds).Contains(x.RecurringJobId))
            .Where(x => x.JobId != null)
            .Select(x => new { x.RecurringJobId, JobId = x.JobId!.Value })
            .ToListAsync(ct);

        if (runs.Count == 0)
        {
            return [];
        }

        var jobIds = runs.ConvertAll(x => x.JobId);
        var states = await context.Set<Job>()
            .Where(x => EF.Parameter(jobIds).Contains(x.Id))
            .Select(x => new { x.Id, x.CurrentState })
            .ToListAsync(ct);
        var alive = states
            .Where(x => x.CurrentState is State.Enqueued or State.Scheduled or State.Processing)
            .Select(x => x.Id)
            .ToHashSet();

        var withARunAlive = runs
            .Where(x => alive.Contains(x.JobId))
            .Select(x => x.RecurringJobId);

        return [.. withARunAlive];
    }

    public static async Task<bool> AnyAliveAsync(DbContext context, int recurringJobId, CancellationToken ct) =>
        (await WithARunAliveAsync(context, [recurringJobId], ct)).Count > 0;
}
