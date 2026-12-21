using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Two processes of four workers each, at one prefetch depth, run a backlog of tenth-of-a-second jobs and a steady
/// stream beside it. Once the first process holds as many jobs as its workers and its prefetch allow, it gets
/// SIGKILL. The jobs it held are sorted by what its handlers had done with them (running, finished but not
/// written, never started there) and timed until they start and end on the survivor. Every job must still end
/// exactly once, the held ones through one recovery each.
/// </summary>
public sealed class PrefetchKillScenario(int prefetch) : IScenario
{
    private const int Backlog = 400;
    private const int CompletedBeforeKill = 100;
    private const int StreamPerTick = 2;

    public string Name => $"prefetch-kill-{prefetch}";

    public bool ExpectedToFail => false;

    public string Question => $"At prefetch {prefetch}, when a busy process is killed, how many jobs had it claimed without starting them, how long do they wait, and does every job still end exactly once?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", PrefetchMeasures.Workers, prefetch: prefetch);
        await trial.StartWorkerAsync("w2", PrefetchMeasures.Workers, prefetch: prefetch);
        var backlog = await trial.PublishAsync<WorkJob>(Backlog, AttemptKinds.Load);

        using var streaming = new CancellationTokenSource();
        var stream = trial.StreamAsync<WorkJob>(StreamPerTick, PrefetchMeasures.StreamTick, AttemptKinds.Load, streaming.Token);

        await trial.WaitUntilAsync(
            $"{CompletedBeforeKill} backlog jobs completed",
            TimeSpan.FromSeconds(60),
            async () => await trial.CountAsync(backlog, State.Completed) >= CompletedBeforeKill);

        // Full: every worker busy and the prefetch taken. A trial whose target never fills is inconclusive.
        var full = true;
        try
        {
            await trial.WaitUntilAsync(
                $"w1 holds {PrefetchMeasures.Workers + prefetch} jobs",
                TimeSpan.FromSeconds(30),
                async () => (await trial.HeldByAsync(w1)).Count >= PrefetchMeasures.Workers + prefetch);
        }
        catch (TimeoutException)
        {
            full = false;
            trial.Note("w1 never held a full set of jobs before the kill");
        }

        var faultAt = await trial.DatabaseNowAsync();
        await trial.KillAsync(w1);
        var killedAt = DateTime.UtcNow;

        // Nothing changes these rows until recovery, a whole InvisibilityTimeout later, so reading them after the
        // kill sees exactly what the dead process held.
        var heldIds = await trial.HeldByAsync(w1);
        var held = PrefetchMeasures.Sort(heldIds, await trial.Effects.ReadAttemptsAsync(), w1.Pid);
        trial.Note($"w1 held {heldIds.Count}: {held.Running.Count} running, {held.Finished.Count} finished but not written, {held.Waiting.Count} never started");

        await trial.WaitUntilAsync(
            "every job w1 held ended",
            SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30),
            async () => await trial.CountActiveAsync(heldIds) == 0);
        await streaming.CancelAsync();
        await stream;

        var stuck = await trial.QuiesceAsync(TimeSpan.FromSeconds(90));
        var attempts = await trial.Effects.ReadAttemptsAsync();
        var waitedToStart = PrefetchMeasures.StartedElsewhere(held.Waiting, attempts, w1.Pid, killedAt);
        var lastEnded = attempts
            .Where(x => heldIds.Contains(x.JobId))
            .Where(x => x.ProcessId != w1.Pid)
            .Max(x => x.FinishedAt);

        trial.Measure("held", heldIds.Count);
        trial.Measure("running", held.Running.Count);
        trial.Measure("finished unwritten", held.Finished.Count);
        trial.Measure("stranded", held.Waiting.Count);
        trial.Measure("stranded start median", PrefetchMeasures.Median(waitedToStart));
        trial.Measure("stranded start max", PrefetchMeasures.Max(waitedToStart));
        trial.Measure("last held ended", lastEnded - killedAt);

        var heldSet = heldIds.ToHashSet();
        var expected = trial.Accepted
            .Select(x => heldSet.Contains(x.Id)
                ? new ExpectedJob(x.Id, State.Completed, JobExposure.Faulted, ExactRequeues: 1)
                : new ExpectedJob(x.Id, State.Completed, JobExposure.Untouched))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: false),
            stuck,
            heldIds.Count == 0 ? null : await trial.LastTerminalAsync(heldIds) - faultAt,
            full);
    }
}
