using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 8. The only worker reaches the database through a relay and works through a backlog of short jobs,
/// so its dispatcher claims again as soon as a claim is done. The relay then discards what the database answers:
/// the next claim commits, and its rows never reach the worker. The controller waits until it sees such rows
/// (Processing, claimed by the worker's server, never started there), then resets the worker's connections. A
/// candidate counts as a lost claim only if its first attempt started well after the reset: a row the worker did
/// receive starts at once, and may simply not have recorded its start yet when the controller looked. Those jobs
/// must wait for recovery and then run exactly once; every other job must still end once.
/// <para>
/// The claim is caught in flight because a busy dispatcher claims back to back. An idle one claims only at its
/// next poll, by when the lost replies have stalled every connection it has and it cannot open a new one.
/// </para>
/// </summary>
public sealed class CutClaimScenario : IScenario
{
    private const int Backlog = 400;
    private const int CompletedBeforeCut = 20;
    private static readonly TimeSpan StartedLate = TimeSpan.FromSeconds(1);

    public string Name => "cut-claim";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => "When the reply to a committed claim is lost, do the claimed jobs still run exactly once?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", 2, relayed: true);
        var load = await trial.PublishAsync<ShortJob>(Backlog, AttemptKinds.Load);
        await trial.WaitUntilAsync(
            $"{CompletedBeforeCut} jobs completed",
            TimeSpan.FromSeconds(60),
            async () => await trial.CountAsync(load, State.Completed) >= CompletedBeforeCut);

        trial.SetRelay(w1, RelayMode.DropToClient);
        var cutAt = await trial.DatabaseNowAsync();
        try
        {
            await trial.WaitUntilAsync(
                "a claim committed while its reply is lost",
                TimeSpan.FromSeconds(15),
                async () => (await NeverStartedAsync(trial, w1)).Count > 0);
        }
        catch (TimeoutException)
        {
            trial.Note("no claim committed while replies were lost: fault missed");
        }

        var candidates = await NeverStartedAsync(trial, w1);
        trial.ResetRelay(w1);
        var resetAt = DateTime.UtcNow;
        trial.SetRelay(w1, RelayMode.Pass);

        var stuck = await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30));
        var (probe, health) = await trial.ProveHealthyAsync(w1);
        var attempts = await trial.Effects.ReadAttemptsAsync();
        var claimed = candidates
            .Where(x => attempts
                .Where(y => y.JobId == x)
                .All(y => y.StartedAt > resetAt + StartedLate))
            .ToHashSet();
        trial.Measure("claimed, reply lost", claimed.Count);
        trial.Measure("candidates started before the reset", candidates.Count - claimed.Count);
        var expected = load
            .Select(x => claimed.Contains(x)
                ? new ExpectedJob(x, State.Completed, JobExposure.Faulted, ExactRequeues: 1, ExactAttempts: 1)
                : new ExpectedJob(x, State.Completed, JobExposure.Faulted))
            .Append(new ExpectedJob(probe, State.Completed, JobExposure.Untouched))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: false),
            stuck,
            claimed.Count == 0 ? null : await trial.LastTerminalAsync([.. claimed]) - cutAt,
            Landing.Checked(claimed.Count > 0),
            AfterStop: () => Task.FromResult(health));
    }

    private static async Task<IReadOnlyList<Guid>> NeverStartedAsync(Trial trial, WorkerProcess worker)
    {
        var held = await trial.HeldByAsync(worker);

        return PrefetchMeasures.Sort(held, await trial.Effects.ReadAttemptsAsync(), worker.Pid).Waiting;
    }
}
