using Microsoft.EntityFrameworkCore;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 6. One worker holds two pinned jobs, two more run a load. The database container itself is killed
/// (SIGKILL: a crash, every connection gone, the database recovering from its log on start) and started again (the
/// run's container keeps its host port, so every process finds it at the same address), down for five seconds or, in the long variant, for longer than
/// <c>InvisibilityTimeout</c>. Once every server beats again and each pinned job has been requeued or renewed, the
/// pinned jobs are released.
/// <para>
/// Must hold: every job ends once; no process exits by itself; every server beats again. In the short variant, when
/// the database was gone for clearly less than <c>InvisibilityTimeout</c> (its outage plus two keep-alive intervals),
/// the pinned jobs keep their claim: no recovery and one run each. In the long variant two attempts of one job may
/// overlap only where a recovery row explains it. Reported: re-runs, the outage, the time to the first completion
/// after it, and the workers' "Dropping poison completion" lines (single worker: its finalizing writes retried).
/// </para>
/// <para>
/// <c>db-crash-single</c> / <c>db-crash-long-single</c> run every worker in single-worker mode (dispatcher off).
/// </para>
/// </summary>
public sealed class DatabaseRestartScenario(bool longer, bool dispatcher = true) : IScenario
{
    private const int LoadJobs = 600;
    private const int CompletedBeforeRestart = 40;
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(5);

    public string Name => (longer ? "db-crash-long" : "db-crash") + (dispatcher ? string.Empty : "-single");

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => longer
        ? "When the database crashes and stays down past the keep-alive timeout, does every job still end exactly once?"
        : "When the database crashes and restarts under load, does every job end once and do running jobs keep their claim?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", 2, dispatcher);
        var pinned = await trial.PublishAsync<PinnedJob>(2, AttemptKinds.Pinned);
        await trial.WaitUntilAsync(
            "two pinned attempts running on w1",
            TimeSpan.FromSeconds(60),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, w1.Pid) == 2
                && await trial.CountAsync(pinned, State.Processing) == 2);
        var w2 = await trial.StartWorkerAsync("w2", 4, dispatcher);
        var w3 = await trial.StartWorkerAsync("w3", 4, dispatcher);
        var load = await trial.PublishAsync<WorkJob>(LoadJobs, AttemptKinds.Load);
        await trial.WaitUntilAsync(
            $"{CompletedBeforeRestart} load jobs completed",
            TimeSpan.FromSeconds(60),
            async () => await trial.CountAsync(load, State.Completed) >= CompletedBeforeRestart);

        var down = longer ? SuiteTimings.InvisibilityTimeout + TimeSpan.FromSeconds(5) : Short;
        var outage = await trial.RestartDatabaseAsync(down);
        var upAt = await trial.DatabaseNowAsync();
        var findings = new List<LedgerViolation>();
        await ExpectAsync(trial, findings, "P2", "every server beats again after the restart", TimeSpan.FromSeconds(60), () => trial.AllBeatSinceAsync(["w1", "w2", "w3"], upAt));
        await ExpectAsync(
            trial,
            findings,
            "P2",
            "each pinned job requeued or renewed after the restart",
            SuiteTimings.RecoveryBound,
            async () => await trial.QueryAsync(context => context.Set<Job>()
                .Where(x => pinned.Contains(x.Id))
                .Where(x => x.CurrentState != State.Processing || x.LastKeepAlive >= upAt)
                .CountAsync()) == pinned.Count);
        trial.Gate.Open();
        trial.Note("gate opened");

        var stuck = await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30));
        trial.Measure("first completion after restart", await trial.FirstTerminalSinceAsync(load, upAt) - upAt);
        trial.Measure("poison completions dropped", new[] { w1, w2, w3 }.Sum(x => trial.CountLogLines(x, "Dropping poison completion")));
        if (!dispatcher)
        {
            trial.Measure("finalizing writes retried", new[] { w1, w2, w3 }.Sum(x => trial.CountLogLines(x, "The finalizing write of job", "hit a transient failure")));
        }

        foreach (var worker in new[] { w1, w2, w3 }.Where(x => x.HasExited))
        {
            findings.Add(new LedgerViolation("P1", null, $"{worker.Options.Name} (pid {worker.Pid}) exited by itself during the trial"));
        }

        // Clearly inside the keep-alive timeout: the last renewal before the stop and the first after the start are at
        // most the outage plus two renewal intervals apart.
        var claimKept = !longer && outage + (SuiteTimings.CancellationCheckInterval * 2) < SuiteTimings.InvisibilityTimeout;
        trial.Measure("pinned must keep their claim", claimKept ? "yes" : "no");

        // The short trial asks whether running jobs keep their claim: an outage too long to tell is not that question,
        // so the fault missed. The long one asks about an outage past the keep-alive timeout, which must have passed.
        var landed = longer ? outage >= SuiteTimings.InvisibilityTimeout : claimKept;
        if (!landed)
        {
            trial.Note(longer
                ? $"the outage ({outage.TotalSeconds:F1} s) did not pass the keep-alive timeout: the fault missed"
                : $"the outage ({outage.TotalSeconds:F1} s) was too long to prove the claims were kept: the fault missed");
        }

        var expected = pinned
            .Select(x => claimKept
                ? new ExpectedJob(x, State.Completed, JobExposure.Faulted, ExactRequeues: 0, ExactAttempts: 1)
                : new ExpectedJob(x, State.Completed, JobExposure.Faulted))
            .Concat(load.Select(x => new ExpectedJob(x, State.Completed, JobExposure.Faulted)))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: longer),
            stuck,
            await trial.LastTerminalAsync(pinned) - upAt,
            Landing.Checked(landed),
            AfterStop: () => Task.FromResult<IReadOnlyList<LedgerViolation>>(findings));
    }

    // A wait whose deadline passing is a finding about the system, not a harness error.
    private static async Task ExpectAsync(Trial trial, List<LedgerViolation> findings, string code, string what, TimeSpan deadline, Func<Task<bool>> condition)
    {
        try
        {
            await trial.WaitUntilAsync(what, deadline, condition);
        }
        catch (TimeoutException ex)
        {
            findings.Add(new LedgerViolation(code, null, ex.Message));
        }
    }
}
