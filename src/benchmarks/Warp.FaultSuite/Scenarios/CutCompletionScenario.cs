using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 5. The target holds two pinned jobs and reaches the database through a relay; a second worker is
/// connected directly. The relay starts discarding what the target sends, the jobs are released, their handlers
/// finish and the target sends their completions into the void. Then the target's database goes away (every
/// connection reset, new ones refused) until recovery has requeued both jobs, and comes back. The completions
/// never committed, so each job must run once more and end Completed once.
/// </summary>
public sealed class CutCompletionScenario(bool dispatcher = true) : IScenario
{
    public string Name => dispatcher ? "cut-completion" : "cut-completion-single";

    public bool ExpectedToFail => false;

    public string Question => "When the connection is cut while completions are being written, does each job still end exactly once?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", 2, dispatcher, relayed: true);
        var pinned = await trial.PublishAsync<PinnedJob>(2, AttemptKinds.Pinned);
        await trial.WaitUntilAsync(
            "two pinned attempts running on w1",
            TimeSpan.FromSeconds(60),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, w1.Pid) == 2
                && await trial.CountAsync(pinned, State.Processing) == 2);
        await trial.StartWorkerAsync("w2", 2, dispatcher);

        var relay = trial.RelayOf(w1);
        trial.SetRelay(w1, RelayMode.DropToDatabase);
        trial.Gate.Open();
        trial.Note("gate opened");
        await trial.WaitUntilAsync(
            "both handlers on w1 finished",
            TimeSpan.FromSeconds(15),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, w1.Pid) == 0);
        var dropped = relay.DroppedToDatabase;
        await trial.WaitUntilAsync(
            "w1 sent more after its handlers finished",
            TimeSpan.FromSeconds(15),
            () => Task.FromResult(relay.DroppedToDatabase > dropped));

        var cutAt = await trial.DatabaseNowAsync();
        trial.SetRelay(w1, RelayMode.Down);
        await trial.WaitUntilAsync(
            "both jobs requeued by recovery",
            SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30),
            async () => await trial.CountLogsAsync(pinned, LedgerEventTypes.Requeued) >= 2);
        trial.SetRelay(w1, RelayMode.Pass);

        var stuck = await trial.QuiesceAsync(TimeSpan.FromSeconds(60));
        trial.Measure("completions dropped", trial.CountLogLines(w1, "Dropping poison completion"));
        var expected = pinned
            .Select(x => new ExpectedJob(x, State.Completed, JobExposure.Faulted, ExactRequeues: 1, ExactAttempts: 2))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: false),
            stuck,
            await trial.LastTerminalAsync(pinned) - cutAt);
    }
}
