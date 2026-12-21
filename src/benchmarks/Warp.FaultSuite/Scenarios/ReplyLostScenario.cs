using Microsoft.EntityFrameworkCore;
using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 4. The target holds two pinned jobs and reaches the database through a relay. The relay starts
/// discarding what the database answers, the jobs are released, and the controller waits on its own connection
/// until a job reads Completed: its completion committed and the reply is lost. Then the target's connections are
/// reset. Every job must be Completed once; one whose completion committed while replies were lost must never be
/// requeued and its handler must have run once. The other may be completed by a retried write or recovered.
/// <para>
/// The relay cannot tell one statement's reply from another's. A completion that needs a second round trip to
/// commit (an explicit transaction) never commits while replies are lost; the trial then reports the fault as
/// MISSED when it passes, and checks the jobs as a cut connection leaves them. Completions written one after the
/// other wait behind the first one's lost reply, so usually only one job lands.
/// </para>
/// </summary>
public sealed class ReplyLostScenario(bool dispatcher = true) : IScenario
{
    public string Name => dispatcher ? "reply-lost" : "reply-lost-single";

    public bool ExpectedToFail => !dispatcher;

    public string Question => "When the reply to a committed completion is lost, is each job still completed once and run once?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var w1 = await trial.StartWorkerAsync("w1", 2, dispatcher, relayed: true);
        var pinned = await trial.PublishAsync<PinnedJob>(2, AttemptKinds.Pinned);
        await trial.WaitUntilAsync(
            "two pinned attempts running on w1",
            TimeSpan.FromSeconds(60),
            async () => await trial.Effects.CountRunningAsync(AttemptKinds.Pinned, w1.Pid) == 2
                && await trial.CountAsync(pinned, State.Processing) == 2);

        trial.SetRelay(w1, RelayMode.DropToClient);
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
        var landed = landedJobs.Count > 0;
        trial.Measure("landed", landedJobs.Count);
        trial.ResetRelay(w1);
        trial.SetRelay(w1, RelayMode.Pass);

        var stuck = await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(30));
        var (probe, health) = await trial.ProveHealthyAsync(w1);
        trial.Measure("completions discarded", trial.CountLogLines(w1, "Discarding the completion"));
        var expected = pinned
            .Select(x => landedJobs.Contains(x)
                ? new ExpectedJob(x, State.Completed, JobExposure.Faulted, ExactRequeues: 0, ExactAttempts: 1)
                : new ExpectedJob(x, State.Completed, JobExposure.Faulted))
            .Append(new ExpectedJob(probe, State.Completed, JobExposure.Untouched))
            .ToList();

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: landedJobs.Count < pinned.Count, ExplainedOverlapAllowed: false),
            stuck,
            null,
            landed,
            AfterStop: () => Task.FromResult(health));
    }
}
