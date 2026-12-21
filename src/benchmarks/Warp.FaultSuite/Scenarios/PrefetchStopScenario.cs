using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Two processes of four workers each, at one prefetch depth, run a backlog of tenth-of-a-second jobs. Once the
/// first holds as many jobs as its workers and its prefetch allow, it is stopped gracefully (SIGTERM). The jobs it
/// held without having started them are followed: run by the stopping process itself, handed back to the queue, or
/// left for recovery, and how long until they started on the other process. Every job must end exactly once.
/// </summary>
public sealed class PrefetchStopScenario(int prefetch) : IScenario
{
    private const int Backlog = 1200;
    private const int CompletedBeforeStop = 100;

    public string Name => $"prefetch-stop-{prefetch}";

    public bool ExpectedToFail => false;

    public string Question => $"At prefetch {prefetch}, when a busy process is stopped gracefully, what happens to the jobs it claimed but had not started, and how long until they run?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", PrefetchMeasures.Workers, prefetch: prefetch);
        await trial.StartWorkerAsync("w2", PrefetchMeasures.Workers, prefetch: prefetch);
        var backlog = await trial.PublishAsync<WorkJob>(Backlog, AttemptKinds.Load);
        await trial.WaitUntilAsync(
            $"{CompletedBeforeStop} backlog jobs completed",
            TimeSpan.FromSeconds(60),
            async () => await trial.CountAsync(backlog, State.Completed) >= CompletedBeforeStop);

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
            trial.Note("w1 never held a full set of jobs before the stop");
        }

        // Read just before the signal: a job that starts on w1 in between is sorted by its attempt below.
        var heldIds = await trial.HeldByAsync(w1);
        var waitingAtStop = PrefetchMeasures.Sort(heldIds, await trial.Effects.ReadAttemptsAsync(), w1.Pid).Waiting;
        var stopDbAt = await trial.DatabaseNowAsync();
        var stopAt = DateTime.UtcNow;
        var clean = await trial.StopAsync(w1);
        trial.Measure("stop took", DateTime.UtcNow - stopAt);
        trial.Measure("stopped cleanly", clean ? "yes" : "no");

        var stuck = await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(60));
        var attempts = await trial.Effects.ReadAttemptsAsync();
        var logs = await trial.QueryAsync(context => context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => waitingAtStop.Contains(x.JobId))
            .Where(x => x.Timestamp >= stopDbAt)
            .Where(x => x.EventType == LedgerEventTypes.Enqueued || x.EventType == LedgerEventTypes.Requeued)
            .Select(x => new { x.JobId, x.EventType, x.WorkerId })
            .ToListAsync());

        var ranOnW1 = waitingAtStop.Count(x => attempts.Any(y => y.JobId == x && y.ProcessId == w1.Pid));
        var handedBack = logs.Count(x => string.Equals(x.EventType, LedgerEventTypes.Enqueued, StringComparison.Ordinal) && x.WorkerId is not null);
        var recovered = logs.Count(x => string.Equals(x.EventType, LedgerEventTypes.Requeued, StringComparison.Ordinal) && x.WorkerId is null);
        var elsewhere = PrefetchMeasures.StartedElsewhere(waitingAtStop, attempts, w1.Pid, stopAt);

        trial.Measure("held", heldIds.Count);
        trial.Measure("not started at stop", waitingAtStop.Count);
        trial.Measure("ran on w1 while stopping", ranOnW1);
        trial.Measure("handed back", handedBack);
        trial.Measure("left to recovery", recovered);
        trial.Measure("ran elsewhere", elsewhere.Count);
        trial.Measure("elsewhere start median", PrefetchMeasures.Median(elsewhere));
        trial.Measure("elsewhere start max", PrefetchMeasures.Max(elsewhere));

        var exposed = waitingAtStop.ToHashSet();
        var expected = trial.Accepted
            .Select(x => new ExpectedJob(x.Id, State.Completed, exposed.Contains(x.Id) ? JobExposure.Faulted : JobExposure.Untouched))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: false, HandBacksAllowed: true),
            stuck,
            null,
            full);
    }
}
