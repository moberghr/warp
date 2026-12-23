using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 7. Three workers run a load of jobs that each take a tenth of a second. Each worker in turn gets
/// SIGTERM, exits and is replaced, while the load runs. A clean stop must lose nothing and leave nothing to
/// recovery: in-flight completions are written, jobs that never started are handed back. Every job must run
/// exactly once, with no recovery row.
/// </summary>
public sealed class RollingStopScenario : IScenario
{
    private const int LoadJobs = 2400;
    private const int CompletedPerStep = 400;

    public string Name => "rolling-stop";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => "When every worker is stopped gracefully in turn under load, does every job run exactly once with nothing left to recovery?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var workers = new[]
        {
            await trial.StartWorkerAsync("w1", 4),
            await trial.StartWorkerAsync("w2", 4),
            await trial.StartWorkerAsync("w3", 4),
        };
        var load = await trial.PublishAsync<WorkJob>(LoadJobs, AttemptKinds.Load);

        var unclean = 0;
        var idle = 0;
        for (var i = 0; i < workers.Length; i++)
        {
            var target = CompletedPerStep * (i + 1);
            await trial.WaitUntilAsync(
                $"{target} load jobs completed",
                TimeSpan.FromSeconds(90),
                async () => await trial.CountAsync(load, State.Completed) >= target);
            // A stop is graceful only over work: the target must hold a running or a not yet started job as it is
            // signalled, else the backlog drained first and the step stopped an idle process.
            var held = await trial.HeldByAsync(workers[i]);
            var at = DateTime.UtcNow;
            var active = PrefetchMeasures.SortAt(held, await trial.Effects.ReadAttemptsAsync(workers[i].Pid), workers[i].Pid, at);
            if (active.Running.Count + active.Waiting.Count == 0)
            {
                idle++;
                trial.Note($"{workers[i].Options.Name} held no running or waiting job when stopped");
            }

            if (!await trial.StopAsync(workers[i]))
            {
                unclean++;
            }

            await trial.StartWorkerAsync($"{workers[i].Options.Name}b", 4);
        }

        trial.Measure("unclean stops", unclean);
        trial.Measure("idle stops", idle);

        // A stop that had to be killed measured a crash, and one over an idle process measured nothing: such a trial
        // says nothing (MISSED).
        var stuck = await trial.QuiesceAsync(TimeSpan.FromSeconds(120));
        var expected = load
            .Select(x => new ExpectedJob(x, State.Completed, JobExposure.Untouched))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: false, ExplainedOverlapAllowed: false, HandBacksAllowed: true),
            stuck,
            null,
            Landing.Checked(unclean == 0 && idle == 0));
    }
}
