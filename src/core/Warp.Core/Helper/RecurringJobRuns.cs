using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;

namespace Warp.Core.Helper;

// One run of a recurring job is alive at a time. Every place that starts a run (the scheduler, the
// manual trigger and a dashboard requeue of a run) asks this first, and claims the definition's Version
// in the same save, so two that read "nothing alive" at once cannot both commit a run.
internal static class RecurringJobRuns
{
    private const string CreatedFor = " recurring job ";

    // Every run of a definition, not just the newest log row: a manual trigger or a skip row written
    // after an older run must not hide it. Scheduled is a run waiting for a delayed retry or a limit.
    // Two reads, the state decided in memory (rule 6.11's lesson): the definitions' job ids through the
    // RecurringJobId index (the history keeps about 100 rows each), then those jobs' states by primary
    // key alone. With the states in SQL, PostgreSQL read every alive job in the table through the job
    // state index instead (measured: 50,200 rows for a backlog of 50,000, as one join and as two steps
    // alike). Each list goes as ONE collection parameter, so a pass over many due definitions is two
    // round trips, whatever their number.
    public static async Task<List<Run>> AliveRunsAsync(DbContext context, int[] recurringJobIds, CancellationToken ct)
    {
        if (recurringJobIds.Length == 0)
        {
            return [];
        }

        var runs = await context.Set<RecurringJobLog>()
            .Where(x => EF.Parameter(recurringJobIds).Contains(x.RecurringJobId))
            .Where(x => x.JobId != null)
            .Select(x => new Run(x.RecurringJobId, x.JobId!.Value))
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

        return runs.FindAll(x => alive.Contains(x.JobId));
    }

    public static async Task<HashSet<int>> WithARunAliveAsync(DbContext context, int[] recurringJobIds, CancellationToken ct) =>
        [.. (await AliveRunsAsync(context, recurringJobIds, ct)).Select(x => x.RecurringJobId)];

    public static async Task<bool> AnyAliveAsync(DbContext context, int recurringJobId, CancellationToken ct) =>
        (await AliveRunsAsync(context, [recurringJobId], ct)).Count > 0;

    // The Created log row of a run names its definition, in every wording Warp has written: the scheduler's, the
    // trigger's and the trigger's before #487 ("was created from recurring job"). The history row cannot be the only
    // source: the cleanup keeps about 100 a definition and a failed run never expires (§8.2), so an old failed run has
    // lost its row while its job, and so its log, is still there. Keep the wording's end: jobs created by earlier
    // versions are read with it.
    public static string ScheduledRunCreated(Guid jobId, int recurringJobId) =>
        $"Job {jobId} created for{CreatedFor}{recurringJobId}";

    public static string TriggeredRunCreated(Guid jobId, int recurringJobId) =>
        $"Job {jobId} was created by a manual trigger of{CreatedFor}{recurringJobId}";

    // The definition each of these jobs is a run of, for the jobs that are runs, and whether the run still has its
    // history row. One read through the JobLog (JobId, EventType, Timestamp) index, the ids as ONE collection
    // parameter: the only cost to a job that is no run. Then, for the runs found, their history rows through the
    // RecurringJobLog.JobId index; a history row names the definition when there is one.
    public static async Task<Dictionary<Guid, RunOf>> DefinitionsOfAsync(DbContext context, Guid[] jobIds, CancellationToken ct)
    {
        var created = await context.Set<JobLog>()
            .Where(x => EF.Parameter(jobIds).Contains(x.JobId))
            .Where(x => x.EventType == JobLogEventTypes.Created)
            .Where(x => x.Message.Contains(CreatedFor))
            .Select(x =>
                new
                {
                    x.JobId,
                    x.Message,
                })
            .ToListAsync(ct);
        var named = new Dictionary<Guid, int>();

        foreach (var row in created)
        {
            if (DefinitionNamedBy(row.JobId, row.Message) is { } recurringJobId)
            {
                named.TryAdd(row.JobId, recurringJobId);
            }
        }

        if (named.Count == 0)
        {
            return [];
        }

        var runIds = named.Keys.ToArray();
        var history = (await context.Set<RecurringJobLog>()
                .Where(x => x.JobId != null)
                .Where(x => EF.Parameter(runIds).Contains(x.JobId!.Value))
                .Select(x => new Run(x.RecurringJobId, x.JobId!.Value))
                .ToListAsync(ct))
            .DistinctBy(x => x.JobId)
            .ToDictionary(x => x.JobId, x => x.RecurringJobId);

        return named.ToDictionary(
            x => x.Key,
            x => history.TryGetValue(x.Key, out var recurringJobId)
                ? new RunOf(recurringJobId, HasHistoryRow: true)
                : new RunOf(x.Value, HasHistoryRow: false));
    }

    // The definition's id from the end of a Created message that begins with this job's id; null for any other message.
    private static int? DefinitionNamedBy(Guid jobId, string message)
    {
        var at = message.LastIndexOf(CreatedFor, StringComparison.Ordinal);

        if (at < 0 || !message.StartsWith($"Job {jobId} ", StringComparison.Ordinal))
        {
            return null;
        }

        return int.TryParse(message.AsSpan(at + CreatedFor.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var recurringJobId)
            ? recurringJobId
            : null;
    }

    public sealed record Run(int RecurringJobId, Guid JobId);

    public readonly record struct RunOf(int RecurringJobId, bool HasHistoryRow);
}
