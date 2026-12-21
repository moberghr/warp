using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Ledger;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// What a scenario hands back once its jobs have quiesced (or its deadline passed): how each accepted job must
/// end, what the trial allows, the jobs still active at the deadline, and the measured recovery time.
/// </summary>
public sealed record ScenarioRun(
    IReadOnlyList<ExpectedJob> Expected,
    TrialRules Rules,
    IReadOnlyList<Guid> Stuck,
    TimeSpan? Recovery);

public interface IScenario
{
    /// <summary>The name used on the command line and in the report.</summary>
    string Name { get; }

    /// <summary>One sentence: the fault and what must hold.</summary>
    string Question { get; }

    Task<ScenarioRun> RunAsync(Trial trial);
}

public static class ScenarioCatalog
{
    public static readonly IReadOnlyList<IScenario> All =
    [
        new ControlScenario(),
        new KillBusyWorkerScenario(),
        new KillAllWorkersScenario(),
    ];
}
