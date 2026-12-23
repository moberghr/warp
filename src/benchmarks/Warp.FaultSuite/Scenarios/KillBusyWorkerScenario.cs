using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 1. The target starts alone with two worker slots and takes two pinned jobs, which fill it: with
/// prefetch off a dispatcher claims only for free slots, so the target holds exactly those two and nothing else.
/// Two more workers then take a load of short jobs. While the load runs the target gets SIGKILL. Its two jobs
/// must be recovered once and completed elsewhere; no other job may be requeued or run twice. Runs in either
/// worker mode (the "-single" name runs every process with the dispatcher off).
/// </summary>
public sealed class KillBusyWorkerScenario(bool dispatcher = true) : IScenario
{
    private const int ShortJobs = 300;
    private const int CompletedBeforeKill = 50;

    public string Name => dispatcher ? "kill-busy" : "kill-busy-single";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => "When a worker process is killed while it runs two jobs, do both end exactly once, and is nothing else touched?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var target = await trial.StartWorkerAsync("w1", 2, dispatcher);
        var pinned = await trial.PublishAsync<PinnedJob>(2, AttemptKinds.Pinned);
        await trial.WaitUntilAsync(
            "two pinned attempts running on the target",
            TimeSpan.FromSeconds(30),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, target.Pid) == 2
                && await trial.CountAsync(pinned, State.Processing) == 2);

        await trial.StartWorkerAsync("w2", 4, dispatcher);
        await trial.StartWorkerAsync("w3", 4, dispatcher);
        var load = await trial.PublishAsync<ShortJob>(ShortJobs, AttemptKinds.Load);
        await trial.WaitUntilAsync(
            $"{CompletedBeforeKill} short jobs completed",
            TimeSpan.FromSeconds(60),
            async () => await trial.CountAsync(load, State.Completed) >= CompletedBeforeKill);

        var lease = await trial.RecoveryLeaseAsync();
        var faultAt = await trial.DatabaseNowAsync();
        await trial.KillAsync(target);
        trial.Measure("recovery lease at kill", lease);
        trial.Note($"recovery lease at the kill: {lease}");
        trial.Gate.Open();
        trial.Note("gate opened");

        var stuck = await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30));
        var recovered = await trial.LastTerminalAsync(pinned);
        trial.Measure("recovery lease after", await trial.RecoveryLeaseAsync());
        var expected = pinned
            .Select(x => new ExpectedJob(x, State.Completed, JobExposure.Faulted, ExactRequeues: 1))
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
