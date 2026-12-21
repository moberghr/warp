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
    // Every run of the definition, not just the newest log row: a manual trigger or a skip row written
    // after an older run must not hide it. Scheduled is a run waiting for a delayed retry or a limit.
    // Two steps, state decided in memory (rule 6.11's lesson): the definition's job ids through the
    // RecurringJobId index (the history keeps about 100 rows), then those jobs' states by primary key
    // alone. With the states in SQL, PostgreSQL read every alive job in the table through the job state
    // index instead, as one join and as two steps alike. The ids go as ONE collection parameter: a
    // history the cleanup has not trimmed yet can hold more than SQL Server's 2,100 parameters.
    public static async Task<bool> AnyAliveAsync(DbContext context, int recurringJobId, CancellationToken ct)
    {
        var jobIds = await context.Set<RecurringJobLog>()
            .Where(x => x.RecurringJobId == recurringJobId)
            .Where(x => x.JobId != null)
            .Select(x => x.JobId!.Value)
            .ToListAsync(ct);

        if (jobIds.Count == 0)
        {
            return false;
        }

        var states = await context.Set<Job>()
            .Where(x => EF.Parameter(jobIds).Contains(x.Id))
            .Select(x => x.CurrentState)
            .ToListAsync(ct);

        return states.Exists(x => x is State.Enqueued or State.Scheduled or State.Processing);
    }
}
