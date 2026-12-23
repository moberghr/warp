using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Effects;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 11. Three workers host a cluster-singleton background service that records its runs (start, a beat every
/// 200 ms, end) in the effect store; waiting servers try the lease every second. The process running it is killed
/// (SIGKILL), or paused (SIGSTOP) until another server has taken the service over and then resumed (SIGCONT).
/// <para>
/// Must hold: another server takes the service over within the lease TTL, one acquire poll and a heartbeat (plus a
/// margin), and, killed, only after the old holder died. Paused and resumed, the old holder notices the lost lease at its
/// next heartbeat and stops: the time both ran (from the resume to the old run's end) is at most one
/// <c>HealthCheckInterval</c> plus a margin. After the stop every recorded run is checked against every other: no two
/// may overlap (a run without an end lasts to its last beat plus one beat interval), except the paused holder's run beside
/// a successor started after the pause, which the bound above judges. Reported: the takeover time and that overlap.
/// </para>
/// </summary>
public sealed class SingletonScenario(bool pause) : IScenario
{
    private const int AcquirePollMs = 1000;

    // The lease TTL Warp ships (BackgroundServiceLeaseTtl unset): the suite does not shorten it.
    private static readonly TimeSpan LeaseTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(1);

    public string Name => pause ? "singleton-pause" : "singleton-kill";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => pause
        ? "When a singleton's holder is paused past its lease and resumes, does it stop within one heartbeat of the new holder?"
        : "When a singleton's holder is killed, does another server take it over within the lease bound?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var runs = new SingletonRuns(Path.Combine(trial.Folder, "effects.db"));
        await runs.EnsureCreatedAsync();
        var extras = new WorkerExtras { Singleton = true, AcquirePollMs = AcquirePollMs };
        trial.Note($"every worker hosts the singleton probe; BackgroundServiceAcquirePollInterval {AcquirePollMs} ms");
        await trial.StartWorkerAsync("w1", 2, configure: x => x with { Extras = extras });
        await trial.StartWorkerAsync("w2", 2, configure: x => x with { Extras = extras });
        await trial.StartWorkerAsync("w3", 2, configure: x => x with { Extras = extras });

        SingletonRun? first = null;
        await trial.WaitUntilAsync(
            "one server running the singleton",
            TimeSpan.FromSeconds(60),
            async () =>
            {
                // Two runs here are judged with every other pair after the stop; the earlier one is the holder.
                first = (await runs.ReadAsync())
                    .Where(x => x.EndedAt is null)
                    .MinBy(x => x.StartedAt);

                return first is not null;
            });
        var holder = trial.Workers.Single(x => x.Pid == first!.ProcessId);
        var findings = new List<LedgerViolation>();
        var faultAt = DateTime.UtcNow;
        if (pause)
        {
            await trial.PauseAsync(holder);
        }
        else
        {
            await trial.KillAsync(holder);
        }

        var takeoverBound = LeaseTtl + TimeSpan.FromMilliseconds(AcquirePollMs) + SuiteTimings.HealthCheckInterval + Margin;
        DateTime? next = null;
        try
        {
            await trial.WaitUntilAsync(
                "another server running the singleton",
                takeoverBound,
                async () =>
                {
                    next = (await runs.ReadAsync())
                        .Where(x => x.ProcessId != holder.Pid)
                        .Where(x => x.StartedAt >= faultAt)
                        .Min(x => (DateTime?)x.StartedAt);

                    return next is not null;
                });
        }
        catch (TimeoutException)
        {
            findings.Add(new LedgerViolation("S1", null, $"no other server took the singleton over within {takeoverBound.TotalSeconds:F0} s of the {(pause ? "pause" : "kill")}"));
        }

        if (next is { } takenOverAt)
        {
            trial.Measure("takeover", takenOverAt - faultAt);
        }

        if (pause)
        {
            await ResumeAsync(trial, runs, holder, first!, findings);
        }

        return new ScenarioRun(
            [],
            new TrialRules(Control: false, RecoveryExpected: false, ExplainedOverlapAllowed: false),
            [],
            next - faultAt,
            Landing.Checked(next is not null),
            AfterStop: async () => [.. findings, .. await OverlapsAsync(trial, runs, holder, first!, faultAt)]);
    }

    // Every pair of runs, every successor included: two may never overlap. Killed, no other run may start before the
    // holder died; paused, the holder's own run beside a successor started after the pause is the one overlap allowed,
    // and S2 bounds it. A run alive before the fault is judged with the holder like any other.
    private async Task<IReadOnlyList<LedgerViolation>> OverlapsAsync(Trial trial, SingletonRuns runs, WorkerProcess holder, SingletonRun first, DateTime faultAt)
    {
        var all = (await runs.ReadAsync())
            .OrderBy(x => x.StartedAt)
            .ToList();
        var findings = new List<LedgerViolation>();
        var diedAt = pause ? (DateTime?)null : trial.Deaths.Single(x => x.ProcessId == holder.Pid).DiedAt;
        foreach (var run in all.Where(x => x.RunId != first.RunId && x.StartedAt < diedAt))
        {
            findings.Add(new LedgerViolation("S1", null, $"{run.ProcessId} started the singleton at {run.StartedAt:HH:mm:ss.fff}, before its holder died"));
        }

        for (var i = 0; i < all.Count; i++)
        {
            for (var j = i + 1; j < all.Count; j++)
            {
                var (a, b) = (all[i], all[j]);
                if (pause && a.RunId == first.RunId && b.StartedAt >= faultAt)
                {
                    continue;
                }

                if (b.StartedAt < EndOf(a))
                {
                    findings.Add(new LedgerViolation("S1", null, $"two singleton runs at once: {a.ProcessId} from {a.StartedAt:HH:mm:ss.fff} and {b.ProcessId} from {b.StartedAt:HH:mm:ss.fff}"));
                }
            }
        }

        trial.Measure("singleton runs", all.Count);

        return findings;
    }

    private static DateTime EndOf(SingletonRun run) => run.EndedAt ?? run.LastBeat + SingletonProbeService.BeatInterval;

    // Resumed, the old holder runs again until its heartbeat finds the lease gone and cancels it; that run's end, from the
    // resume, is the time two holders ran at once.
    private static async Task ResumeAsync(Trial trial, SingletonRuns runs, WorkerProcess holder, SingletonRun first, List<LedgerViolation> findings)
    {
        var resumedAt = DateTime.UtcNow;
        await trial.ResumeAsync(holder);
        var bound = SuiteTimings.HealthCheckInterval + Margin;
        SingletonRun? old = null;
        try
        {
            await trial.WaitUntilAsync(
                "the resumed holder stopped its run",
                TimeSpan.FromSeconds(30),
                async () =>
                {
                    old = (await runs.ReadAsync()).Single(x => x.RunId == first.RunId);

                    return old.EndedAt is not null;
                });
        }
        catch (TimeoutException)
        {
            findings.Add(new LedgerViolation("S2", null, "the resumed holder never stopped its run: two holders for 30 s and more"));

            return;
        }

        var overlap = old!.EndedAt!.Value - resumedAt;
        trial.Measure("both ran", overlap);
        if (overlap > bound)
        {
            findings.Add(new LedgerViolation("S2", null, $"the resumed holder ran {overlap.TotalSeconds:F1} s beside the new one, more than one heartbeat ({SuiteTimings.HealthCheckInterval.TotalSeconds:F0} s) and a {Margin.TotalSeconds:F0} s margin"));
        }
    }
}
