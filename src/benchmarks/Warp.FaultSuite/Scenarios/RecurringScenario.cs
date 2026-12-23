using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>Where scenario R's kill aims.</summary>
public enum RecurringFault
{
    /// <summary>Inside a scheduler pass: the scheduler is firing definitions and has not committed.</summary>
    Scheduler = 1,

    /// <summary>During a run: the worker running a recurring job's handler.</summary>
    Run = 2,
}

/// <summary>
/// Scenario R. Three workers, the recurring scheduler looking every second; definitions fire every two seconds.
/// <see cref="RecurringFault.Scheduler"/>: sixty short definitions, and the server holding the scheduler's lease is
/// killed while its transaction is firing them (seen from outside, as in scenario 9). <see cref="RecurringFault.Run"/>:
/// one definition whose job holds at the gate, beside ten short ones; the worker running it is killed, and the gate
/// opens.
/// <para>
/// Must hold: never two runs of one definition at once (their handler attempts never overlap; a killed attempt ends
/// when its process died); no occurrence fired twice (each firing is on a later occurrence than the one before); every
/// firing's job ends once, run once unless the killed worker held it. An occurrence the scheduler passed over while the
/// previous run was still alive is reported, not failed. The scheduler kill is decided afterwards: each occurrence the
/// killed pass was firing must have been fired after the kill, by another server; otherwise the trial is MISSED when it
/// passes. The run kill always lands (the attempt was running on the killed process).
/// </para>
/// </summary>
public sealed class RecurringScenario(RecurringFault fault) : IScenario
{
    private const int GridSeconds = 2;
    private const string Cron = "*/2 * * * * *";
    private const string Task = "RecurringJobScheduler";
    private const string Long = "long";
    private static readonly TimeSpan Observe = TimeSpan.FromSeconds(12);

    public string Name => fault == RecurringFault.Scheduler ? "recurring-kill-scheduler" : "recurring-kill-run";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => fault == RecurringFault.Scheduler
        ? "When the recurring scheduler is killed mid-pass, is every occurrence fired at most once and no definition run twice at once?"
        : "When the worker running a recurring job is killed, is the definition never run twice at once and no occurrence fired twice?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var extras = new WorkerExtras { RecurringIntervalMs = 1000 };
        trial.Note("every worker: RecurringJobSchedulerInterval 1000 ms");
        await trial.StartWorkerAsync("w1", 4, configure: x => x with { Extras = extras });
        await trial.StartWorkerAsync("w2", 4, configure: x => x with { Extras = extras });
        await trial.StartWorkerAsync("w3", 4, configure: x => x with { Extras = extras });

        var names = Enumerable.Range(1, fault == RecurringFault.Scheduler ? 60 : 10)
            .Select(x => $"tick-{x:D2}")
            .ToList();
        foreach (var name in names)
        {
            await trial.RegisterRecurringAsync<ShortJob>(name, Cron);
        }

        if (fault == RecurringFault.Run)
        {
            await trial.RegisterRecurringAsync<PinnedJob>(Long, Cron);
            names.Add(Long);
        }

        trial.Note($"registered {names.Count} recurring definitions, every {GridSeconds} s");
        var (dead, held, judge) = fault == RecurringFault.Scheduler
            ? await KillSchedulerAsync(trial)
            : await KillRunAsync(trial);

        // Let the cluster fire on for a while after the fault, then stop the definitions and let what fired finish.
        var resumedAt = await trial.DatabaseNowAsync();
        await trial.WaitUntilAsync(
            $"{Observe.TotalSeconds:F0} s of firings after the fault",
            Observe + TimeSpan.FromSeconds(30),
            async () => await trial.DatabaseNowAsync() >= resumedAt + Observe);
        var (landed, takeover) = await judge();
        await trial.DisableRecurringAsync(names);
        var fired = await FiringsAsync(trial);
        var jobs = fired.ConvertAll(x => x.JobId);
        var stuck = await trial.QuiesceRowsAsync(jobs, "every fired job terminal", SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30));
        trial.Measure("firings", fired.Count);
        trial.Measure("occurrences passed over", PassedOver(fired));

        var ranOnDead = (await trial.Effects.ReadAttemptsAsync())
            .Where(x => x.ProcessId == dead)
            .Select(x => x.JobId)
            .ToHashSet();
        var expected = jobs.ConvertAll(x => new ExpectedJob(x, State.Completed, held.Contains(x) || ranOnDead.Contains(x) ? JobExposure.Faulted : JobExposure.Untouched));

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: dead is not null, ExplainedOverlapAllowed: false),
            stuck,
            takeover,
            Landing.Checked(landed),
            AfterStop: () => CheckFiringsAsync(trial));
    }

    // The kill is judged after the cluster has fired on for a while: another server takes the lease only once the killed
    // one's lapses, seconds after the kill.
    private static async Task<(int? Dead, HashSet<Guid> Held, Func<Task<(bool Landed, TimeSpan? Takeover)>> Judge)> KillSchedulerAsync(Trial trial)
    {
        var kill = await trial.KillWhileFiringAsync(Task, TimeSpan.FromSeconds(40));
        if (kill is not { } found)
        {
            return (null, [], () => System.Threading.Tasks.Task.FromResult((false, (TimeSpan?)null)));
        }

        var held = (await trial.HeldByAsync(found.Worker)).ToHashSet();
        trial.Measure("killed", found.Worker.Options.Name);
        trial.Measure("firing at kill", found.Firing.Count);

        return (found.Worker.Pid, held, () => JudgeSchedulerKillAsync(trial, found.KilledAt, found.Firing));
    }

    private static async Task<(bool Landed, TimeSpan? Takeover)> JudgeSchedulerKillAsync(
        Trial trial,
        DateTime killedAt,
        IReadOnlyList<(int Id, DateTime? NextExecution)> firing)
    {
        // Each occurrence the killed pass was firing: its firing is the first one at or after it. Stamped after the kill,
        // another server fired it after the pass was rolled back; stamped before, the pass had committed.
        var fired = await FiringsAsync(trial);
        var before = 0;
        var after = 0;
        foreach (var (id, next) in firing)
        {
            var stamped = fired
                .Where(x => x.DefinitionId == id)
                .Where(x => next is null || x.CreatedAt >= next)
                .Min(x => (DateTime?)x.CreatedAt);
            if (stamped > killedAt)
            {
                after++;
            }
            else if (stamped is not null)
            {
                before++;
            }
        }

        var firstAfter = fired
            .Where(x => x.CreatedAt > killedAt)
            .Min(x => (DateTime?)x.CreatedAt);
        trial.Measure("fired after kill", after);
        trial.Measure("committed before kill", before);
        trial.Note($"of the {firing.Count} definitions being fired at the kill: {after} fired after it, {before} committed before it");
        var takeover = firstAfter - killedAt;
        trial.Measure("takeover", takeover);

        // Landed only when every definition the killed pass was firing was fired again after the kill and none had
        // committed before it.
        return (firing.Count > 0 && after == firing.Count && before == 0, takeover);
    }

    private static async Task<(int? Dead, HashSet<Guid> Held, Func<Task<(bool Landed, TimeSpan? Takeover)>> Judge)> KillRunAsync(Trial trial)
    {
        var running = await WaitForLongRunAsync(trial);
        var worker = trial.Workers.Single(x => x.Pid == running.ProcessId);
        var held = (await trial.HeldByAsync(worker)).ToHashSet();
        var killedAt = await trial.DatabaseNowAsync();
        await trial.KillAsync(worker);
        trial.Gate.Open();
        trial.Note("gate opened");
        trial.Measure("killed", worker.Options.Name);
        await trial.WaitUntilAsync(
            "the killed run recovered and completed",
            SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(10),
            async () => await trial.CountAsync([running.JobId], State.Completed) == 1);
        var recovered = await trial.LastTerminalAsync([running.JobId]);

        var takeover = recovered - killedAt;

        return (worker.Pid, held, () => System.Threading.Tasks.Task.FromResult((true, takeover)));
    }

    // The first firing of the long definition holds at the gate; the attempt names the process running it.
    private static async Task<HandlerAttempt> WaitForLongRunAsync(Trial trial)
    {
        HandlerAttempt? running = null;
        await trial.WaitUntilAsync(
            "the long definition's run holding at the gate",
            TimeSpan.FromSeconds(30),
            async () =>
            {
                var longJobs = (await FiringsAsync(trial))
                    .Where(x => string.Equals(x.Definition, Long, StringComparison.Ordinal))
                    .Select(x => x.JobId)
                    .ToHashSet();
                running = (await trial.Effects.ReadAttemptsAsync())
                    .FirstOrDefault(x => longJobs.Contains(x.JobId) && x.FinishedAt is null);

                return running is not null;
            });

        return running!;
    }

    private static Task<List<Firing>> FiringsAsync(Trial trial) =>
        trial.QueryAsync(async context =>
        {
            var definitions = await context.Set<RecurringJob>()
                .AsNoTracking()
                .Select(x =>
                    new
                    {
                        x.Id,
                        x.Name,
                    })
                .ToDictionaryAsync(x => x.Id, x => x.Name ?? "-");
            var logs = await context.Set<RecurringJobLog>()
                .AsNoTracking()
                .Where(x => !x.Skipped)
                .Where(x => x.JobId != null)
                .Select(x =>
                    new
                    {
                        x.RecurringJobId,
                        x.JobId,
                        x.CreatedAt,
                    })
                .ToListAsync();

            return logs.ConvertAll(x => new Firing(x.RecurringJobId, definitions.GetValueOrDefault(x.RecurringJobId, "-"), x.JobId!.Value, x.CreatedAt));
        });

    // A firing moves the definition's next run to the first occurrence after it, so the next firing can be no earlier
    // than that; every occurrence between the two was passed over (the previous run was still alive). A measure only,
    // read from pass times as R2 is: a pass that was late counts its occurrence in the slot it ran in.
    private static int PassedOver(List<Firing> fired) =>
        fired
            .GroupBy(x => x.DefinitionId)
            .Sum(x => Pairs(x).Sum(y => Math.Max(0, (int)((Slot(y.Later.CreatedAt) - Slot(y.Earlier.CreatedAt)) - 1))));

    private static long Slot(DateTime time) => time.Ticks / TimeSpan.FromSeconds(GridSeconds).Ticks;

    private static IEnumerable<(Firing Earlier, Firing Later)> Pairs(IEnumerable<Firing> firings)
    {
        var ordered = firings
            .OrderBy(x => x.CreatedAt)
            .ToList();

        return ordered.Zip(ordered.Skip(1));
    }

    private static async Task<IReadOnlyList<LedgerViolation>> CheckFiringsAsync(Trial trial)
    {
        var fired = await FiringsAsync(trial);
        var attempts = (await trial.Effects.ReadAttemptsAsync())
            .ToLookup(x => x.JobId);
        var deaths = trial.Deaths
            .GroupBy(x => x.ProcessId)
            .ToDictionary(x => x.Key, x => x.Min(y => y.DiedAt));
        var violations = new List<LedgerViolation>();
        foreach (var definition in fired.GroupBy(x => x.Definition, StringComparer.Ordinal))
        {
            // No occurrence twice: a later firing on the same occurrence slot as the one before it. Warp stores no
            // occurrence per firing (the log row and the job carry the pass time; the definition keeps only its latest),
            // so the slot is worked out from the pass time. That is exact for what it can see, because a firing moves the
            // next run to the first occurrence after the pass: a firing earlier than that grid point fired an occurrence
            // already fired. A second firing of one occurrence landing after that grid point looks like an on-time firing
            // of the next one and is not seen here; R1 (never two runs alive) stays exact either way.
            foreach (var (earlier, later) in Pairs(definition).Where(x => Slot(x.Later.CreatedAt) <= Slot(x.Earlier.CreatedAt)))
            {
                violations.Add(new LedgerViolation("R2", later.JobId, $"definition {definition.Key} fired twice on one occurrence: {earlier.CreatedAt:HH:mm:ss.fff} and {later.CreatedAt:HH:mm:ss.fff}"));
            }

            // Never two runs alive: the handler attempts of its jobs, on one host clock, never overlap across jobs.
            var windows = definition
                .SelectMany(x => attempts[x.JobId])
                .Select(x => (x.JobId, x.StartedAt, End: x.FinishedAt ?? deaths.GetValueOrDefault(x.ProcessId, DateTime.MaxValue)))
                .OrderBy(x => x.StartedAt)
                .ToList();
            var latest = (JobId: Guid.Empty, End: DateTime.MinValue);
            foreach (var window in windows)
            {
                if (window.JobId != latest.JobId && window.StartedAt < latest.End)
                {
                    violations.Add(new LedgerViolation("R1", window.JobId, $"definition {definition.Key}: job {window.JobId} started at {window.StartedAt:HH:mm:ss.fff} while job {latest.JobId} still ran"));
                }

                if (window.End > latest.End)
                {
                    latest = (window.JobId, window.End);
                }
            }
        }

        return violations;
    }

    private sealed record Firing(int DefinitionId, string Definition, Guid JobId, DateTime CreatedAt);
}
