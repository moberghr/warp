using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// kill-busy for jobs marked <c>[NoRestart]</c>: the worker running two of them is killed. Recovery must fail each
/// once rather than requeue it: each ends Failed with its one attempt and no requeue, and the load beside it is
/// untouched. The kill always lands (the attempts were running on the killed process).
/// </summary>
public sealed class KillBusyNoRestartScenario : IScenario
{
    private const int ShortJobs = 300;
    private const int CompletedBeforeKill = 50;

    public string Name => "kill-busy-no-restart";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => "When a worker is killed while it runs two [NoRestart] jobs, does each end Failed once, never run again?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var target = await trial.StartWorkerAsync("w1", 2);
        var pinned = await trial.PublishAsync<PinnedNoRestartJob>(2, AttemptKinds.Pinned);
        await trial.WaitUntilAsync(
            "two [NoRestart] attempts running on the target",
            TimeSpan.FromSeconds(30),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, target.Pid) == 2
                && await trial.CountAsync(pinned, State.Processing) == 2);

        await trial.StartWorkerAsync("w2", 4);
        await trial.StartWorkerAsync("w3", 4);
        var load = await trial.PublishAsync<ShortJob>(ShortJobs, AttemptKinds.Load);
        await trial.WaitUntilAsync(
            $"{CompletedBeforeKill} short jobs completed",
            TimeSpan.FromSeconds(60),
            async () => await trial.CountAsync(load, State.Completed) >= CompletedBeforeKill);

        var faultAt = await trial.DatabaseNowAsync();
        await trial.KillAsync(target);
        trial.Gate.Open();
        trial.Note("gate opened");

        var stuck = await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30));
        var recovered = await trial.LastTerminalAsync(pinned);
        var expected = pinned
            .Select(x => new ExpectedJob(x, State.Failed, JobExposure.Faulted, ExactRequeues: 0, ExactAttempts: 1))
            .Concat(load.Select(x => new ExpectedJob(x, State.Completed, JobExposure.Untouched)))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: false),
            stuck,
            recovered - faultAt,
            Landing.ByConstruction("the target is killed only once two pinned attempts run on its pid and both jobs read Processing"));
    }
}
