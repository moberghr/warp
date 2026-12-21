using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 3. The target holds two pinned jobs and is paused (SIGSTOP) past its keep-alive. Once recovery has
/// requeued both jobs and a second worker has started them, the second attempts are released and complete. Then
/// the target resumes and its first attempts are released too, late. The jobs must keep the outcome of the
/// attempts that held the claim; the late completions must be refused and counted nowhere. Two attempts at once
/// are allowed here, because a recovery row explains them.
/// </summary>
public sealed class PauseLateAttemptScenario(bool dispatcher = true) : IScenario
{
    public string Name => dispatcher ? "pause-late" : "pause-late-single";

    public bool ExpectedToFail => false;

    public string Question => "When a paused worker comes back after its jobs ran elsewhere, do its late completions change nothing?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", 2, dispatcher);
        var pinned = await trial.PublishAsync<PinnedJob>(2, AttemptKinds.Pinned);
        await trial.WaitUntilAsync(
            "two pinned attempts running on w1",
            TimeSpan.FromSeconds(60),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, w1.Pid) == 2
                && await trial.CountAsync(pinned, State.Processing) == 2);

        var w2 = await trial.StartWorkerAsync("w2", 2, dispatcher);
        var pausedAt = await trial.DatabaseNowAsync();
        await trial.PauseAsync(w1);
        await trial.WaitUntilAsync(
            "both jobs recovered and running again on w2",
            SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, w2.Pid) == 2);
        trial.Measure("pause to second attempts", await trial.DatabaseNowAsync() - pausedAt);

        trial.Gate.OpenFor(w2.Pid);
        trial.Note("gate opened for w2");
        await trial.WaitUntilAsync(
            "both jobs completed by their second attempts",
            TimeSpan.FromSeconds(30),
            async () => await trial.CountAsync(pinned, State.Completed) == 2);
        var recovered = await trial.LastTerminalAsync(pinned);

        await trial.ResumeAsync(w1);
        trial.Gate.OpenFor(w1.Pid);
        trial.Note("gate opened for w1");
        await trial.WaitUntilAsync(
            "the late attempts on w1 finished",
            TimeSpan.FromSeconds(30),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, w1.Pid) == 0);

        // The late completions are written (and refused) by w1 right after its handlers return, or at the latest
        // by its final flush when the trial stops it.
        var stuck = await trial.QuiesceAsync(TimeSpan.FromSeconds(10));
        var expected = pinned
            .Select(x => new ExpectedJob(x, State.Completed, JobExposure.Faulted, ExactRequeues: 1, ExactAttempts: 2))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: true),
            stuck,
            recovered - pausedAt);
    }
}
