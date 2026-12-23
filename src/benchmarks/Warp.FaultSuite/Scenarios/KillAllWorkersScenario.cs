using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 2. Two workers with two slots each, each filled by two pinned jobs, and a backlog nobody can claim
/// yet. Both get SIGKILL, so no server that saw the old claims or leases survives. Two fresh servers start. The
/// four pinned jobs must be recovered once by servers that never saw them, and the backlog must run exactly once
/// with no requeue.
/// </summary>
public sealed class KillAllWorkersScenario : IScenario
{
    private const int Backlog = 200;

    public string Name => "kill-all";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => "When every worker process is killed and fresh ones start, does every held and waiting job end exactly once?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", 2);
        var first = await trial.PublishAsync<PinnedJob>(2, AttemptKinds.Pinned);
        await trial.WaitUntilAsync(
            "two pinned attempts running on w1",
            TimeSpan.FromSeconds(30),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, w1.Pid) == 2);

        var w2 = await trial.StartWorkerAsync("w2", 2);
        var second = await trial.PublishAsync<PinnedJob>(2, AttemptKinds.Pinned);
        await trial.WaitUntilAsync(
            "two pinned attempts running on w2",
            TimeSpan.FromSeconds(30),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, w2.Pid) == 2);

        var pinned = first.Concat(second).ToList();
        await trial.WaitUntilAsync(
            "four pinned jobs Processing",
            TimeSpan.FromSeconds(30),
            async () => await trial.CountAsync(pinned, State.Processing) == 4);

        var backlog = await trial.PublishAsync<ShortJob>(Backlog, AttemptKinds.Load);

        var faultAt = await trial.DatabaseNowAsync();
        await trial.KillAsync(w1);
        await trial.KillAsync(w2);
        trial.Gate.Open();
        trial.Note("gate opened");

        await trial.StartWorkerAsync("w3", 4);
        await trial.StartWorkerAsync("w4", 4);

        var stuck = await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(45));
        var recovered = await trial.LastTerminalAsync(pinned);
        var expected = pinned
            .Select(x => new ExpectedJob(x, State.Completed, JobExposure.Faulted, ExactRequeues: 1))
            .Concat(backlog.Select(x => new ExpectedJob(x, State.Completed, JobExposure.Untouched)))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: false),
            stuck,
            recovered - faultAt,
            Landing.ByConstruction("each worker is killed only once two pinned attempts run on its pid and all four jobs read Processing"));
    }
}
