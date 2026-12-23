using Microsoft.EntityFrameworkCore;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 6, long variant. One worker holds two pinned jobs, a second runs a load; both reach the database
/// through relays. The database goes away for every worker (connections reset, new ones refused) for longer
/// than <c>InvisibilityTimeout</c>, then comes back. Once both servers beat again and each pinned job has
/// either been requeued or had its keep-alive renewed, the jobs are released. Every job must end exactly once;
/// two attempts of one job may overlap only where a recovery row explains it. A third worker, idle on a queue of its
/// own and cut too, gets jobs published during the outage; each must run once, and the time from the link's return to
/// their completion is reported. <c>outage-long-single</c> runs every worker in single-worker mode (dispatcher off).
/// </summary>
public sealed class LongOutageScenario(bool dispatcher = true) : IScenario
{
    private const int LoadJobs = 400;
    private const int CompletedBeforeOutage = 40;
    private const int Arrivals = 20;
    private const string ArrivalQueue = "fault-arrivals";

    public string Name => dispatcher ? "outage-long" : "outage-long-single";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => "When the database is unreachable for longer than the keep-alive timeout, does every job still end exactly once?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", 2, dispatcher, relayed: true);
        var pinned = await trial.PublishAsync<PinnedJob>(2, AttemptKinds.Pinned);
        await trial.WaitUntilAsync(
            "two pinned attempts running on w1",
            TimeSpan.FromSeconds(60),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, w1.Pid) == 2
                && await trial.CountAsync(pinned, State.Processing) == 2);
        var w2 = await trial.StartWorkerAsync("w2", 4, dispatcher, relayed: true);

        // An idle worker on a queue of its own: jobs published to it during the outage show whether a wake lost while
        // the link was down leaves them waiting out a polling backoff once it is back.
        var w3 = await trial.StartWorkerAsync("w3", 2, dispatcher, relayed: true, configure: x => x with { Extras = new WorkerExtras { Queues = [ArrivalQueue] } });
        var load = await trial.PublishAsync<WorkJob>(LoadJobs, AttemptKinds.Load);
        await trial.WaitUntilAsync(
            $"{CompletedBeforeOutage} load jobs completed",
            TimeSpan.FromSeconds(60),
            async () => await trial.CountAsync(load, State.Completed) >= CompletedBeforeOutage);

        var downAt = await trial.DatabaseNowAsync();
        trial.SetRelay(w1, RelayMode.Down);
        trial.SetRelay(w2, RelayMode.Down);
        trial.SetRelay(w3, RelayMode.Down);
        var arrivals = await trial.PublishToQueueAsync<ShortJob>(Arrivals, ArrivalQueue, AttemptKinds.Probe);

        // The outage's length is the fault itself, measured on the database clock.
        var outage = SuiteTimings.InvisibilityTimeout + TimeSpan.FromSeconds(5);
        await trial.WaitUntilAsync(
            $"the outage has lasted {outage.TotalSeconds:F0} s",
            outage + TimeSpan.FromSeconds(30),
            async () => await trial.DatabaseNowAsync() >= downAt + outage);
        var upAt = await trial.DatabaseNowAsync();
        trial.SetRelay(w1, RelayMode.Pass);
        trial.SetRelay(w2, RelayMode.Pass);
        trial.SetRelay(w3, RelayMode.Pass);
        trial.Measure("outage", upAt - downAt);

        await trial.WaitUntilAsync(
            "both servers beat again",
            TimeSpan.FromSeconds(60),
            () => trial.AllBeatSinceAsync(["w1", "w2", "w3"], upAt));
        await trial.WaitUntilAsync(
            "each pinned job requeued or renewed",
            SuiteTimings.RecoveryBound,
            async () => await trial.QueryAsync(context => context.Set<Job>()
                .Where(x => pinned.Contains(x.Id))
                .Where(x => x.CurrentState != State.Processing || x.LastKeepAlive >= upAt)
                .CountAsync()) == 2);
        var resolved = await trial.DatabaseNowAsync();
        trial.Measure("pinned settled after outage", resolved - upAt);

        trial.Gate.Open();
        trial.Note("gate opened");
        var stuck = await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30));
        trial.Measure("first completion after outage", await trial.FirstTerminalSinceAsync(load, upAt) - upAt);
        trial.Measure("arrivals: first done after outage", await trial.FirstTerminalSinceAsync(arrivals, upAt) - upAt);
        trial.Measure("arrivals: last done after outage", await trial.LastTerminalAsync(arrivals) - upAt);
        var expected = pinned
            .Concat(load)
            .Select(x => new ExpectedJob(x, State.Completed, JobExposure.Faulted))
            .Concat(arrivals.Select(x => new ExpectedJob(x, State.Completed, JobExposure.Untouched)))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: true),
            stuck,
            await trial.LastTerminalAsync(pinned) - upAt,
            Landing.ByConstruction("the links come back only once the outage, measured on the database clock, has passed InvisibilityTimeout"));
    }
}
