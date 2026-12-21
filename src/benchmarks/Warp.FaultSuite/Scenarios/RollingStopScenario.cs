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

    public bool ExpectedToFail => false;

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
        for (var i = 0; i < workers.Length; i++)
        {
            var target = CompletedPerStep * (i + 1);
            await trial.WaitUntilAsync(
                $"{target} load jobs completed",
                TimeSpan.FromSeconds(90),
                async () => await trial.CountAsync(load, State.Completed) >= target);
            if (!await trial.StopAsync(workers[i]))
            {
                unclean++;
            }

            await trial.StartWorkerAsync($"{workers[i].Options.Name}b", 4);
        }

        trial.Measure("unclean stops", unclean);

        // A stop that had to be killed measured a crash, not a graceful stop: such a trial says nothing (MISSED).
        var stuck = await trial.QuiesceAsync(TimeSpan.FromSeconds(120));
        var expected = load
            .Select(x => new ExpectedJob(x, State.Completed, JobExposure.Untouched))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: false, ExplainedOverlapAllowed: false, HandBacksAllowed: true),
            stuck,
            null,
            unclean == 0);
    }
}
