using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// One worker runs a burst of short jobs; the moment the controller sees the last of them Completed, the worker
/// gets SIGKILL. No job may be lost, requeued or run twice. The success count the worker had not yet written
/// is the measurement: the stats deficit, reported and never failed (worker-path counters are buffered in
/// memory), while an over-count still fails.
/// </summary>
public sealed class KillAfterCompletionScenario(bool dispatcher = true) : IScenario
{
    private const int ShortJobs = 400;

    public string Name => dispatcher ? "kill-after-complete" : "kill-after-complete-single";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => "When a worker is killed right after completing jobs, are the jobs intact, and how many successes go uncounted?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", 4, dispatcher);
        var load = await trial.PublishAsync<ShortJob>(ShortJobs, AttemptKinds.Load);
        await trial.WaitUntilAsync(
            "every job completed",
            TimeSpan.FromSeconds(90),
            async () => await trial.CountAsync(load, State.Completed) == ShortJobs);

        var killAt = await trial.DatabaseNowAsync();
        await trial.KillAsync(w1);
        trial.Measure("kill after last completion", killAt - await trial.LastTerminalAsync(load));

        var stuck = await trial.QuiesceAsync(TimeSpan.FromSeconds(10));
        var expected = load
            .Select(x => new ExpectedJob(x, State.Completed, JobExposure.Untouched))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: false, ExplainedOverlapAllowed: false),
            stuck,
            null,
            Landing.ByConstruction("the kill is sent only once every job reads Completed"));
    }
}
