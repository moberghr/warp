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
/// attempts that held the claim; a late attempt is ended as taken over, or its completion is refused, and counted
/// nowhere. Two attempts at once
/// are allowed here, because a recovery row explains them.
/// </summary>
public sealed class PauseLateAttemptScenario(bool dispatcher = true) : IScenario
{
    public string Name => dispatcher ? "pause-late" : "pause-late-single";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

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

        // A late attempt ends one of two ways, and either leaves the job as the second attempt left it: its worker
        // saw the run taken over first and ended it without a write (it says so at Debug), or it wrote the late
        // completion and the run id refused it. The fault landed only when w1 says one or the other for each job: a
        // finished handler proves its effect was recorded, not what became of its completion.
        bool Ended(Guid job) =>
            trial.CountLogLines(w1, $"Discarding the completion of job {job}") > 0
            || trial.CountLogLines(w1, $"Job {job} is no longer this run's") > 0;
        var refused = false;
        try
        {
            await trial.WaitUntilAsync(
                "w1 ended the late attempt of each job without changing it",
                TimeSpan.FromSeconds(15),
                () => Task.FromResult(pinned.All(Ended)));
            refused = true;
        }
        catch (TimeoutException)
        {
            trial.Note("w1 neither refused a late completion nor ended a taken-over run for each job: the fault missed");
        }

        trial.Measure("late completions refused", pinned.Count(x => trial.CountLogLines(w1, $"Discarding the completion of job {x}") > 0));
        trial.Measure("late attempts ended as taken over", pinned.Count(x => trial.CountLogLines(w1, $"Job {x} is no longer this run's") > 0));

        var stuck = await trial.QuiesceAsync(TimeSpan.FromSeconds(10));
        var expected = pinned
            .Select(x => new ExpectedJob(x, State.Completed, JobExposure.Faulted, ExactRequeues: 1, ExactAttempts: 2))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: true),
            stuck,
            recovered - pausedAt,
            Landing.Checked(refused));
    }
}
