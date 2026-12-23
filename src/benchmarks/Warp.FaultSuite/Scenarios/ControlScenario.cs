using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// No fault. Two workers, two pinned jobs held at the gate and then released, and a load of short jobs. Every
/// job must run exactly once, and the success count must equal the job count. A failure here means the harness
/// is wrong, and the fault trials of the run are void.
/// </summary>
public sealed class ControlScenario : IScenario
{
    private const int ShortJobs = 200;

    public string Name => "control";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => "With no fault, does every job run exactly once and is it counted exactly once?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        await trial.StartWorkerAsync("w1", 4);
        await trial.StartWorkerAsync("w2", 4);

        await trial.PublishAsync<PinnedJob>(2, AttemptKinds.Pinned);
        await trial.WaitUntilAsync(
            "both pinned jobs running",
            TimeSpan.FromSeconds(30),
            async () => (await trial.Effects.ReadAttemptsAsync()).Count(x => x.FinishedAt is null) == 2);

        await trial.PublishAsync<ShortJob>(ShortJobs, AttemptKinds.Load);
        trial.Gate.Open();
        trial.Note("gate opened");

        var stuck = await trial.QuiesceAsync(TimeSpan.FromSeconds(60));
        var expected = trial.Accepted
            .Select(x => new ExpectedJob(x.Id, State.Completed, JobExposure.Untouched))
            .ToList();

        return new ScenarioRun(expected, new TrialRules(Control: true, RecoveryExpected: false, ExplainedOverlapAllowed: false), stuck, null, Landing.ByConstruction("no fault: the trial every other one is measured against"));
    }
}
