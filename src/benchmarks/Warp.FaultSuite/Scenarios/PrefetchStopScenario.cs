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

    private int Capacity => PrefetchMeasures.Workers + prefetch;

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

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

        // Reads until the target is full and signals right after that read. The held set of that read is sorted
        // afterwards from the final attempt record: fullness as of the read (a job claimed after it is not in the
        // set), and what happened to each job as of the signal, so a job that started in between counts as started
        // before the stop, not as one the stop left waiting.
        var stopDbAt = await trial.DatabaseNowAsync();
        var (heldIds, readAt) = await PrefetchMeasures.WaitForFullAsync(trial, w1, Capacity);
        // w1's worker ids, read before its stop removes them: a job it claimed after the held set was read and still
        // held at its exit is the stop's too.
        var w1Workers = (await trial.OwnersAsync())
            .Where(x => string.Equals(x.Value, w1.Options.Name, StringComparison.Ordinal))
            .Select(x => x.Key)
            .ToHashSet();
        var stopAt = DateTime.UtcNow;
        var clean = await trial.StopAsync(w1);
        var leftByStop = (await trial.ProcessingAsync())
            .Where(x => x.Owner is { } owner && w1Workers.Contains(owner))
            .Select(x => x.Id)
            .ToHashSet();
        trial.Measure("stop took", DateTime.UtcNow - stopAt);
        trial.Measure("stopped cleanly", clean ? "yes" : "no");

        var stuck = await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(60));
        var attempts = await trial.Effects.ReadAttemptsAsync();
        var atRead = PrefetchMeasures.SortAt(heldIds, attempts, w1.Pid, readAt);
        var waitingAtStop = PrefetchMeasures.SortAt(heldIds, attempts, w1.Pid, stopAt).Waiting;

        // Full: every worker running and the prefetch taken when the held set was read. A finished job whose
        // completion was not written does not count: its worker was free. A stop that had to be killed is not a
        // graceful stop.
        var full = atRead.Running.Count + atRead.Waiting.Count >= Capacity;
        if (!full)
        {
            trial.Note($"w1 was not full before the stop ({atRead.Running.Count} running, {atRead.Waiting.Count} not started): the fault missed");
        }

        if (!clean)
        {
            trial.Note("w1 did not stop gracefully: the fault missed");
        }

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
        trial.Measure("running before stop", atRead.Running.Count);
        trial.Measure("not started before stop", atRead.Waiting.Count);
        trial.Measure("started before the signal", atRead.Waiting.Count - waitingAtStop.Count);
        trial.Measure("not started at stop", waitingAtStop.Count);
        trial.Measure("ran on w1 while stopping", ranOnW1);
        trial.Measure("handed back", handedBack);
        trial.Measure("left to recovery", recovered);
        trial.Measure("left Processing by the stop", leftByStop.Count);
        trial.Measure("ran elsewhere", elsewhere.Count);
        trial.Measure("elsewhere start median", PrefetchMeasures.Median(elsewhere));
        trial.Measure("elsewhere start max", PrefetchMeasures.Max(elsewhere));

        var exposed = waitingAtStop.ToHashSet();
        exposed.UnionWith(leftByStop);
        var expected = trial.Accepted
            .Select(x => new ExpectedJob(x.Id, State.Completed, exposed.Contains(x.Id) ? JobExposure.Faulted : JobExposure.Untouched))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: false, HandBacksAllowed: true),
            stuck,
            null,
            full && clean);
    }
}
