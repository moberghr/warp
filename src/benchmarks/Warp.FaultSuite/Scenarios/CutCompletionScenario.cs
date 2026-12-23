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
/// <para>
/// The relay counts bytes, not statements, so what the target sent after its handlers finished may have been a
/// heartbeat. That only triggers the cut. The fault counts as landed when the target's own log shows a completion
/// write that failed: a completion flush that hit a failure (dispatcher), or the job's finalizing write that
/// failed (single worker: its retry line, or EF's failed update). Without one the trial says nothing (MISSED).
/// </para>
/// </summary>
public sealed class CutCompletionScenario(bool dispatcher = true) : IScenario
{
    public string Name => dispatcher ? "cut-completion" : "cut-completion-single";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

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
        var sentBefore = relay.DroppedToDatabase;
        await trial.WaitUntilAsync(
            "w1 sent something after its handlers finished (a completion, or perhaps a heartbeat)",
            TimeSpan.FromSeconds(15),
            () => Task.FromResult(relay.DroppedToDatabase > sentBefore));

        var cutAt = await trial.DatabaseNowAsync();
        trial.SetRelay(w1, RelayMode.Down);
        await trial.WaitUntilAsync(
            "both jobs requeued by recovery",
            SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30),
            async () => await trial.CountLogsAsync(pinned, LedgerEventTypes.Requeued) >= 2);
        trial.SetRelay(w1, RelayMode.Pass);

        var stuck = await trial.QuiesceAsync(TimeSpan.FromSeconds(60));
        // A range whose retries ran out is left to recovery with one line; an entry dropped after a split, with another.
        var dropped = trial.CountLogLines(w1, "Dropping poison completion") + trial.CountLogLines(w1, "Could not write the completions");
        var failedWrites = dispatcher
            ? trial.CountLogLines(w1, "Completion flush hit a transient failure") + dropped
            // The single worker's own retry line, on every provider: on SQL Server the first attempt fails in its
            // BEGIN TRANSACTION (a round trip there; Npgsql sends BEGIN with the UPDATE) and the retries at connection
            // open, so EF never logs a failed UPDATE. Its failed UPDATE stays counted where nothing retried it.
            : trial.CountLogLines(w1, "The finalizing write of job", "hit a transient failure")
                + trial.CountLogLines(w1, "Failed executing DbCommand", "UPDATE warp.job SET");
        trial.Measure("completions dropped", dropped);
        trial.Measure("completion writes failed", failedWrites);
        if (failedWrites == 0)
        {
            trial.Note("w1 logged no failed completion write: the fault missed");
        }

        var expected = pinned
            .Select(x => new ExpectedJob(x, State.Completed, JobExposure.Faulted, ExactRequeues: 1, ExactAttempts: 2))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: false),
            stuck,
            await trial.LastTerminalAsync(pinned) - cutAt,
            Landing.Checked(failedWrites > 0));
    }
}
