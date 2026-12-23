using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 10, for the ScheduledJobActivation lease. Three workers; a backlog of jobs scheduled for one instant a few
/// seconds ahead. When they fall due, the server holding the task's lease is killed while its transaction has taken
/// due rows and not committed (seen from outside, as in scenario 9). Its lease must lapse and another server must
/// activate them; each job is activated once (one activation row), runs once unless the killed server held it, and
/// ends once. The takeover time (kill to the first activation by another server) is reported.
/// <para>
/// Whether the kill fell inside the pass is decided afterwards: every row it was taking must have been activated
/// after the kill, by another server. Otherwise the trial is MISSED when it passes. The router's and the
/// Orchestrator's leases are held only while they run when other servers are alive, so killing their holder is
/// scenario 9's kill; their takeover times are reported there.
/// </para>
/// </summary>
public sealed class ActivationKillScenario : IScenario
{
    private const int Jobs = 3000;
    private const string Task = "ScheduledJobActivation";
    private static readonly TimeSpan DueIn = TimeSpan.FromSeconds(5);

    public string Name => "kill-activation";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => "When the server activating scheduled jobs is killed mid-pass, does another take over and activate each job exactly once?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        await trial.StartWorkerAsync("w1", 4);
        await trial.StartWorkerAsync("w2", 4);
        await trial.StartWorkerAsync("w3", 4);
        var dueAt = await trial.DatabaseNowAsync() + DueIn;
        var jobs = await trial.ScheduleAsync<ShortJob>(Jobs, dueAt, AttemptKinds.Load);

        // A pass falls due on the task's grid, up to one ScheduledActivationInterval (10 s) after the jobs do.
        var kill = await trial.KillWhileWritingAsync(Task, JobKind.Job, State.Scheduled, DueIn + TimeSpan.FromSeconds(30));
        var held = kill is null ? [] : await trial.HeldByAsync(kill.Worker);
        if (kill is not null)
        {
            trial.Measure("killed", kill.Worker.Options.Name);
            trial.Measure("writing at kill", kill.Writing.Count);
            trial.Measure("jobs it held", held.Count);
        }

        var stuck = await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(60));
        var (landed, takeover) = kill is null ? (false, (TimeSpan?)null) : await JudgeAsync(trial, kill);
        var dead = kill?.Worker.Pid;
        var ranOnDead = (await trial.Effects.ReadAttemptsAsync())
            .Where(x => x.ProcessId == dead)
            .Select(x => x.JobId)
            .ToHashSet();
        var expected = jobs
            .Select(x => new ExpectedJob(x, State.Completed, held.Contains(x) || ranOnDead.Contains(x) ? JobExposure.Faulted : JobExposure.Untouched))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: kill is not null, ExplainedOverlapAllowed: false),
            stuck,
            takeover,
            Landing.Checked(landed),
            AfterStop: () => ActivatedOnceAsync(trial, jobs));
    }

    // An activation writes one "Enqueued" row with no worker (a hand-back has one); two would mean two activations.
    private static async Task<IReadOnlyList<LedgerViolation>> ActivatedOnceAsync(Trial trial, IReadOnlyList<Guid> jobs)
    {
        var jobIds = jobs.ToArray();
        var counts = await trial.QueryAsync(context => context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => EF.Parameter(jobIds).Contains(x.JobId))
            .Where(x => x.EventType == LedgerEventTypes.Enqueued)
            .Where(x => x.WorkerId == null)
            .GroupBy(x => x.JobId)
            .Select(x =>
                new
                {
                    x.Key,
                    Count = x.Count(),
                })
            .ToDictionaryAsync(x => x.Key, x => x.Count));

        return
        [
            .. jobs
                .Where(x => counts.GetValueOrDefault(x) != 1)
                .Select(x => new LedgerViolation("L10", x, $"{counts.GetValueOrDefault(x)} activation rows, expected exactly one")),
        ];
    }

    // Inside the pass, the kill rolled it back: every row it was taking was activated after the kill. One stamped before
    // the kill was committed before it.
    private static async Task<(bool Landed, TimeSpan? Takeover)> JudgeAsync(Trial trial, TaskKill kill)
    {
        var writing = kill.Writing.ToArray();
        var written = await trial.QueryAsync(context => context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => EF.Parameter(writing).Contains(x.JobId))
            .Where(x => x.EventType == LedgerEventTypes.Enqueued)
            .Where(x => x.WorkerId == null)
            .Select(x => x.Timestamp)
            .ToListAsync());
        var firstAfter = await trial.QueryAsync(context => context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.EventType == LedgerEventTypes.Enqueued)
            .Where(x => x.WorkerId == null)
            .Where(x => x.Timestamp > kill.KilledAt)
            .MinAsync(x => (DateTime?)x.Timestamp));
        var before = written.Count(x => x <= kill.KilledAt);
        var after = written.Count(x => x > kill.KilledAt);
        trial.Measure("rewritten after kill", after);
        trial.Measure("committed before kill", before);
        trial.Note($"of the {writing.Length} rows taken at the kill: {after} activated again after it, {before} committed before it");
        var takeover = firstAfter - kill.KilledAt;
        trial.Measure("takeover", takeover);

        // Landed only when every row being written at the kill was written again after it and none had committed before.
        return (writing.Length > 0 && after == writing.Length && before == 0, takeover);
    }
}
