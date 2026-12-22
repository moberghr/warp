using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 12. One worker with database push on (shipped settings: with push, its polling backs off to five minutes),
/// idle; the controller publishes probe jobs, one at a time, through a publisher that announces its saves. Between
/// probes the worker idles ten seconds, so its polling has backed off and a probe is picked up by its wake.
/// The fault hits the worker's listener connection only:
/// reset, its backend is ended by the server (<c>pg_terminate_backend</c>) and probes are published at once, in the
/// reconnect window; silent, its backend is frozen inside the database container (SIGSTOP), so the connection stays
/// open and carries nothing, and a probe is published into the silence, then the backend is let go.
/// <para>
/// Must hold: no work lost, every probe runs once. Reported: the wake latency (save to handler start) before the fault,
/// in it, and after the listener is back. The fault's evidence: the terminate call signalled the backend and a new
/// listener backend replaced it; the frozen backend's state read stopped.
/// </para>
/// </summary>
public sealed class PushListenerScenario(bool silent) : IScenario
{
    private const int Baseline = 2;
    private const int InReconnect = 3;
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(10);

    // The shipped push polling ceiling, plus a margin: a probe only polling finds.
    private static readonly TimeSpan PollingCeiling = TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(30);

    public string Name => silent ? "push-silent" : "push-reset";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => silent
        ? "When the push listener's connection goes silent, is no work lost, and how late is it picked up?"
        : "When the push listener's connection is reset, is no work lost, and how soon does push work again?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        // The fault is on a PostgreSQL listener's backend; SQL Server's push (Service Broker) has no such connection.
        if (SuiteProvider.Of(trial.ConnectionString) != SuiteProviderKind.PostgreSql)
        {
            trial.Note("does not apply: the listener fault is PostgreSQL's (LISTEN backend)");

            return new ScenarioRun([], new TrialRules(Control: false, RecoveryExpected: false, ExplainedOverlapAllowed: false), [], null, false);
        }

        var w1 = await trial.StartWorkerAsync("w1", 2, configure: x => x with { Extras = new WorkerExtras { Push = true } });
        trial.Note("w1: database push on");
        var findings = new List<LedgerViolation>();
        var probes = new List<Guid>();
        var listener = 0;
        await trial.WaitUntilAsync("w1's listener on the database", TimeSpan.FromSeconds(30), async () =>
        {
            var backends = await trial.ListenerBackendsAsync();
            listener = backends.Count == 1 ? backends[0] : 0;

            return listener != 0;
        });

        for (var i = 1; i <= Baseline; i++)
        {
            await IdleAsync(trial);
            probes.Add(await ProbeAsync(trial, w1, $"wake before the fault #{i}", TimeSpan.FromSeconds(30), findings));
        }

        var landed = silent
            ? await SilenceAsync(trial, w1, listener, probes, findings)
            : await ResetAsync(trial, w1, listener, probes, findings);

        var stuck = await trial.QuiesceAsync(TimeSpan.FromSeconds(60));
        var expected = probes.ConvertAll(x => new ExpectedJob(x, State.Completed, JobExposure.Untouched));

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: false, ExplainedOverlapAllowed: false),
            stuck,
            null,
            landed,
            AfterStop: () => Task.FromResult<IReadOnlyList<LedgerViolation>>(findings));
    }

    private static async Task<bool> ResetAsync(Trial trial, WorkerProcess worker, int listener, List<Guid> probes, List<LedgerViolation> findings)
    {
        await IdleAsync(trial);
        var signalled = await trial.TerminateBackendAsync(listener);
        var resetAt = DateTime.UtcNow;
        trial.Note($"listener backend {listener}: pg_terminate_backend returned {signalled}");
        for (var i = 1; i <= InReconnect; i++)
        {
            probes.Add(await ProbeAsync(trial, worker, $"wake in the reconnect window #{i}", PollingCeiling, findings));
        }

        var replaced = 0;
        try
        {
            await trial.WaitUntilAsync("a new listener backend for w1", TimeSpan.FromSeconds(60), async () =>
            {
                var backends = await trial.ListenerBackendsAsync();
                replaced = backends.FirstOrDefault(x => x != listener);

                return replaced != 0;
            });
            trial.Measure("listener back after", DateTime.UtcNow - resetAt);
        }
        catch (TimeoutException ex)
        {
            findings.Add(new LedgerViolation("W1", null, ex.Message));
        }

        await IdleAsync(trial);
        probes.Add(await ProbeAsync(trial, worker, "wake after the listener is back", PollingCeiling, findings));

        return signalled && replaced != 0;
    }

    private static async Task<bool> SilenceAsync(Trial trial, WorkerProcess worker, int listener, List<Guid> probes, List<LedgerViolation> findings)
    {
        var database = trial.Database ?? throw new InvalidOperationException("The trial has no database container.");
        var pid = listener.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (stopped, _) = await database.ExecAsync("sh", "-c", $"kill -STOP {pid}");
        var (_, stat) = await database.ExecAsync("cat", $"/proc/{pid}/stat");

        // /proc/<pid>/stat: "pid (comm) state ...", the state a single letter after the closing parenthesis.
        var state = stat.Length > stat.LastIndexOf(')') + 2 ? stat[stat.LastIndexOf(')') + 2] : '?';
        var frozen = stopped == 0 && state == 'T';
        trial.Note($"listener backend {listener}: SIGSTOP exit {stopped}, state {state}");
        try
        {
            await IdleAsync(trial);
            probes.Add(await ProbeAsync(trial, worker, "wake while the listener is silent", PollingCeiling, findings));
        }
        finally
        {
            var (resumed, _) = await database.ExecAsync("sh", "-c", $"kill -CONT {pid}");
            trial.Note($"listener backend {listener}: SIGCONT exit {resumed}");
        }

        await IdleAsync(trial);
        probes.Add(await ProbeAsync(trial, worker, "wake after the listener is let go", PollingCeiling, findings));

        return frozen;
    }

    // Publishes one announced probe and waits for it; its wake latency is from the save to its handler's start.
    private static async Task<Guid> ProbeAsync(Trial trial, WorkerProcess worker, string label, TimeSpan deadline, List<LedgerViolation> findings)
    {
        var (id, savedAt) = await trial.PublishPushedAsync(AttemptKinds.Probe);
        try
        {
            await trial.WaitUntilAsync($"probe ({label}) completed", deadline, async () => await trial.CountAsync([id], State.Completed) == 1);
        }
        catch (TimeoutException ex)
        {
            findings.Add(new LedgerViolation("W1", id, ex.Message));
            trial.Measure(label, "not run");

            return id;
        }

        var started = (await trial.Effects.ReadAttemptsAsync())
            .Where(x => x.JobId == id)
            .Where(x => x.ProcessId == worker.Pid)
            .Min(x => (DateTime?)x.StartedAt);
        trial.Measure(label, started - savedAt);

        return id;
    }

    private static async Task IdleAsync(Trial trial)
    {
        var from = await trial.DatabaseNowAsync();
        await trial.WaitUntilAsync($"{Idle.TotalSeconds:F0} s idle", Idle + TimeSpan.FromSeconds(30), async () => await trial.DatabaseNowAsync() >= from + Idle);
    }
}
