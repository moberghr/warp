using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Ledger;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// What a scenario hands back once its jobs have quiesced (or its deadline passed): how each accepted job must
/// end, what the trial allows, the jobs still active at the deadline, and the measured recovery time.
/// <paramref name="Landed"/>, required: whether the fault hit the moment it aims at, checked (a miss makes the trial
/// MISSED, inconclusive), by construction with the reason, or not applicable on this database with the reason
/// (N/A). <paramref name="Parents"/>: the
/// messages and batches it accepted, checked by <see cref="ParentLedger"/>, their children by the job rules.
/// <paramref name="AfterStop"/>: a scenario's own hard checks, run once every worker has stopped.
/// </summary>
public sealed record ScenarioRun(
    IReadOnlyList<ExpectedJob> Expected,
    TrialRules Rules,
    IReadOnlyList<Guid> Stuck,
    TimeSpan? Recovery,
    Landing Landed,
    ParentPlan? Parents = null,
    Func<Task<IReadOnlyList<LedgerViolation>>>? AfterStop = null);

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
    /// <summary>The suite a run without <c>--suite</c> or <c>--scenarios</c> runs, and the weekly workflow's.</summary>
    public const string WeeklySuite = "weekly";

    // Named once, so a suite holds the scenario itself, not its name: a renamed scenario stays in its suites.
    private static readonly IScenario Control = new ControlScenario();
    private static readonly IScenario KillBusy = new KillBusyWorkerScenario();
    private static readonly IScenario KillAll = new KillAllWorkersScenario();

    public static readonly IReadOnlyList<IScenario> All =
    [
        Control,
        KillBusy,
        KillAll,
        new KillBusyWorkerScenario(dispatcher: false),
        new PauseLateAttemptScenario(),
        new PauseLateAttemptScenario(dispatcher: false),
        new ReplyLostScenario(),
        new ReplyLostScenario(dispatcher: false),
        new CutCompletionScenario(),
        new CutCompletionScenario(dispatcher: false),
        new CutClaimScenario(),
        new LongOutageScenario(),
        new LongOutageScenario(dispatcher: false),
        new RollingStopScenario(),
        new KillAfterCompletionScenario(),
        new KillAfterCompletionScenario(dispatcher: false),
        new KillBusyNoRestartScenario(),
        .. Enum.GetValues<HolderLimit>().SelectMany(x => Enum.GetValues<HolderFault>().Select(y => new LimitHolderScenario(x, y))),
        .. PrefetchMeasures.Depths.Select(x => new PrefetchKillScenario(x)),
        .. PrefetchMeasures.Depths.Select(x => new PrefetchShareScenario(x)),
        .. PrefetchMeasures.Depths.Select(x => new PrefetchStopScenario(x)),
        new ParentKillScenario(ParentFault.FanOut),
        new ParentKillScenario(ParentFault.Finalize),
        new ActivationKillScenario(),
        new OutboxScenario(),
        new RecurringScenario(RecurringFault.Scheduler),
        new RecurringScenario(RecurringFault.Run),
        new DatabaseRestartScenario(longer: false),
        new DatabaseRestartScenario(longer: true),
        new DatabaseRestartScenario(longer: false, dispatcher: false),
        new DatabaseRestartScenario(longer: true, dispatcher: false),
        new SingletonScenario(pause: false),
        new SingletonScenario(pause: true),
        new PushListenerScenario(silent: false),
        new PushListenerScenario(silent: true),
        new BridgeKillScenario(),
    ];

    /// <summary>
    /// The suites <c>--suite</c> names and the fault workflow passes: <c>short</c> (the no-fault control and the two
    /// kills, minutes) and <c>weekly</c> (every scenario).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<IScenario>> Suites = new Dictionary<string, IReadOnlyList<IScenario>>(StringComparer.Ordinal)
    {
        ["short"] = [Control, KillBusy, KillAll],
        [WeeklySuite] = All,
    };

    public static IScenario? Find(string name) => All.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.Ordinal));
}
