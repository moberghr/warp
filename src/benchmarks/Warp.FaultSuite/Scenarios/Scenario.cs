using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Ledger;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// What a scenario hands back once its jobs have quiesced (or its deadline passed): how each accepted job must
/// end, what the trial allows, the jobs still active at the deadline, and the measured recovery time.
/// <paramref name="Landed"/> is false when the fault provably missed the moment it aims at (the trial is then
/// inconclusive, not passed), and null for a scenario whose fault always lands.
/// </summary>
public sealed record ScenarioRun(
    IReadOnlyList<ExpectedJob> Expected,
    TrialRules Rules,
    IReadOnlyList<Guid> Stuck,
    TimeSpan? Recovery,
    bool? Landed = null);

public interface IScenario
{
    /// <summary>The name used on the command line and in the report.</summary>
    string Name { get; }

    /// <summary>One sentence: the fault and what must hold.</summary>
    string Question { get; }

    /// <summary>
    /// The ledger invariants a scenario known to fail today breaks; empty for one expected to pass. It still runs
    /// and is still checked. A trial whose ledger broke only these is a known failure (XFAIL), which the run's exit
    /// code ignores; any other invariant, a stuck job, or a trial that could not run to its end is unexpected.
    /// </summary>
    IReadOnlySet<string> ExpectedViolations { get; }

    Task<ScenarioRun> RunAsync(Trial trial);
}

public static class ScenarioCatalog
{
    public static readonly IReadOnlyList<IScenario> All =
    [
        new ControlScenario(),
        new KillBusyWorkerScenario(),
        new KillAllWorkersScenario(),
        new KillBusyWorkerScenario(dispatcher: false),
        new PauseLateAttemptScenario(),
        new PauseLateAttemptScenario(dispatcher: false),
        new ReplyLostScenario(),
        new ReplyLostScenario(dispatcher: false),
        new CutCompletionScenario(),
        new CutCompletionScenario(dispatcher: false),
        new CutClaimScenario(),
        new LongOutageScenario(),
        new RollingStopScenario(),
        new KillAfterCompletionScenario(),
        new KillAfterCompletionScenario(dispatcher: false),
        .. PrefetchMeasures.Depths.Select(x => new PrefetchKillScenario(x)),
        .. PrefetchMeasures.Depths.Select(x => new PrefetchShareScenario(x)),
        .. PrefetchMeasures.Depths.Select(x => new PrefetchStopScenario(x)),
    ];
}
