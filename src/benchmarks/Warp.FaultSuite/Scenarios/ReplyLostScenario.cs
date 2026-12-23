using Microsoft.EntityFrameworkCore;
using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 4. The target holds two pinned jobs and reaches the database through a relay. The relay is set to
/// discard what the database answers on a connection once that connection sends the completion statement, the
/// jobs are released, and the controller waits on its own connection until a job reads Completed: its completion
/// committed and the reply is lost. Then the target's connections are reset. Every job must be Completed once; one
/// whose completion committed while its reply was lost must never be requeued and its handler must have run once.
/// The other may be completed by a retried write or recovered.
/// <para>
/// Aimed at the completion statement (found by its text, <see cref="CompletionMarker"/>) because dropping every
/// answer at once also starved the flush of a connection: the pooled ones were stuck behind lost replies to other
/// statements, and opening a new one waits for the database's handshake, so the completion was never sent. On SQL
/// Server the completion commits in a second round trip; the relay lets the statement's reply through and drops the
/// COMMIT's. A completion that still does not commit while its reply is lost is reported as MISSED when the trial
/// passes.
/// </para>
/// </summary>
public sealed class ReplyLostScenario : IScenario
{
    public string Name => "reply-lost";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => "When the reply to a committed completion is lost, is each job still completed once and run once?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", 2, relayed: true);
        var pinned = await trial.PublishAsync<PinnedJob>(2, AttemptKinds.Pinned);
        await trial.WaitUntilAsync(
            "two pinned attempts running on w1",
            TimeSpan.FromSeconds(60),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, w1.Pid) == 2
                && await trial.CountAsync(pinned, State.Processing) == 2);

        // On SQL Server the completion commits in a round trip of its own after the statement (the provider's own
        // transaction): the statement's reply is let through, so the COMMIT is sent and its reply is the one lost.
        trial.DropRepliesAfter(w1, CompletionMarker(trial), SuiteProvider.Of(trial.ConnectionString) == SuiteProviderKind.SqlServer ? 1 : 0);
        trial.Gate.Open();
        trial.Note("gate opened");
        try
        {
            await trial.WaitUntilAsync(
                "a completion committed while its reply is lost",
                TimeSpan.FromSeconds(15),
                async () => await trial.CountAsync(pinned, State.Completed) > 0);
        }
        catch (TimeoutException)
        {
            trial.Note("no completion committed while replies were lost: fault missed");
        }

        var landedJobs = (await trial.QueryAsync(context => context.Set<Warp.Core.Entities.Job>()
                .Where(x => pinned.Contains(x.Id))
                .Where(x => x.CurrentState == State.Completed)
                .Select(x => x.Id)
                .ToListAsync()))
            .ToHashSet();
        // A completion that committed on a connection the relay never marked had its reply delivered: not the fault.
        var marked = trial.MarkedConnections(w1);
        var landed = landedJobs.Count > 0 && marked > 0;
        trial.Measure("landed", landed ? landedJobs.Count : 0);
        trial.Measure("connections that sent the completion", marked);
        trial.ResetRelay(w1);
        trial.SetRelay(w1, RelayMode.Pass);

        var stuck = await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30));
        var (probe, health) = await trial.ProveHealthyAsync(w1);
        trial.Measure("completions discarded", trial.CountLogLines(w1, "Discarding the completion"));
        var expected = pinned
            .Select(x => landed && landedJobs.Contains(x)
                ? new ExpectedJob(x, State.Completed, JobExposure.Faulted, ExactRequeues: 0, ExactAttempts: 1)
                : new ExpectedJob(x, State.Completed, JobExposure.Faulted))
            .Append(new ExpectedJob(probe, State.Completed, JobExposure.Untouched))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: landedJobs.Count < pinned.Count, ExplainedOverlapAllowed: false),
            stuck,
            null,
            Landing.Checked(landed),
            AfterStop: () => Task.FromResult(health));
    }

    // Text only the batched completion statement carries (the providers' CompleteJobsAsync).
    private static string CompletionMarker(Trial trial) =>
        SuiteProvider.Of(trial.ConnectionString) == SuiteProviderKind.PostgreSql ? "WITH done AS (" : "] INTO @done";
}
