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

    private int Capacity => PrefetchMeasures.Workers + prefetch;

    public bool ExpectedToFail => false;

    public string Question => $"At prefetch {prefetch}, when a busy process is killed, how many jobs had it claimed without starting them, how long do they wait, and does every job still end exactly once?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", PrefetchMeasures.Workers, prefetch: prefetch);
        await trial.StartWorkerAsync("w2", PrefetchMeasures.Workers, prefetch: prefetch);
        var backlog = await trial.PublishAsync<WorkJob>(Backlog, AttemptKinds.Load);

        using var streaming = new CancellationTokenSource();
        var stream = trial.StreamAsync<WorkJob>(StreamPerTick, PrefetchMeasures.StreamTick, AttemptKinds.Load, streaming.Token);
        IReadOnlyList<Guid> heldIds;
        DateTime faultAt;
        DateTime killedAt;
        try
        {
            await trial.WaitUntilAsync(
                $"{CompletedBeforeKill} backlog jobs completed",
                TimeSpan.FromSeconds(60),
                async () => await trial.CountAsync(backlog, State.Completed) >= CompletedBeforeKill);

            // Waits for the target to look full; whether it was is decided below, from what it held at the kill.
            try
            {
                await trial.WaitUntilAsync(
                    $"w1 holds {Capacity} jobs",
                    TimeSpan.FromSeconds(30),
                    async () => (await trial.HeldByAsync(w1)).Count >= Capacity);
            }
            catch (TimeoutException)
            {
                trial.Note("w1 never held a full set of jobs before the kill");
            }

            faultAt = await trial.DatabaseNowAsync();
            await trial.KillAsync(w1);
            killedAt = DateTime.UtcNow;

            // Nothing changes these rows until recovery, a whole InvisibilityTimeout later, so reading them after
            // the kill sees exactly what the dead process held.
            heldIds = await trial.HeldByAsync(w1);
            await trial.WaitUntilAsync(
                "every job w1 held ended",
                SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30),
                async () => await trial.CountActiveAsync(heldIds) == 0);
        }
        finally
        {
            // Also when a wait fails: the stream must not go on publishing while the trial is torn down.
            await streaming.CancelAsync();
            await stream;
        }

        var stuck = await trial.QuiesceAsync(TimeSpan.FromSeconds(90));

        // Sorted by the final attempt record: the dead process wrote nothing after the kill, so its attempts are
        // exactly what had started there. A finished job whose completion was not written does not count toward
        // full: its worker was free.
        var attempts = await trial.Effects.ReadAttemptsAsync();
        var held = PrefetchMeasures.Sort(heldIds, attempts, w1.Pid);
        var full = held.Running.Count + held.Waiting.Count >= Capacity;
        trial.Note($"w1 held {heldIds.Count}: {held.Running.Count} running, {held.Finished.Count} finished but not written, {held.Waiting.Count} never started{(full ? string.Empty : "; not full, so the fault missed")}");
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
