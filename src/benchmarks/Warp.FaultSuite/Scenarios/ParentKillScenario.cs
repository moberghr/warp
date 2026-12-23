using Microsoft.EntityFrameworkCore;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>Where scenario 9's kill aims.</summary>
public enum ParentFault
{
    /// <summary>Inside a routing pass: the router has claimed messages and is writing their children.</summary>
    FanOut = 1,

    /// <summary>Inside a finalizing pass: the Orchestrator is ending batches and releasing their continuations.</summary>
    Finalize = 2,
}

/// <summary>
/// Scenario 9. Three workers; a backlog of parents. <see cref="ParentFault.FanOut"/>: messages with two handlers each,
/// and the server holding the MessageRouting lease is killed while its transaction has claimed messages and not
/// committed. <see cref="ParentFault.Finalize"/>: batches of two jobs, each with a continuation batch of one job, and
/// the server holding the Orchestration lease is killed while its transaction is ending batches.
/// <para>
/// The moment is seen from outside (rows an open transaction has written, under that server's lease) and can pass
/// between the look and the kill, so the trial decides afterwards whether the kill fell inside: the rows it was
/// writing must have been written again by another server after the kill (a message's single "Routed" row, a batch's
/// expiry, both stamped on the database clock). Otherwise the trial is MISSED when it passes.
/// </para>
/// <para>
/// Must hold: each message has one child per handler and one "Routed" row, each batch its items and its continuation;
/// every parent ends once, consistent with its children; every child ends once, run once unless the killed server
/// held it; continuations are released exactly when their batch completed (L11, L12, and the job rules).
/// </para>
/// </summary>
public sealed class ParentKillScenario(ParentFault fault) : IScenario
{
    private const int Messages = 1500;
    private const int Batches = 400;
    private const int ItemsPerBatch = 2;

    private static readonly IReadOnlySet<string> FanOutHandlers = new HashSet<string>(
        [typeof(FanOutFirstHandler).FullName!, typeof(FanOutSecondHandler).FullName!],
        StringComparer.Ordinal);
    private const int FinalizeSignalIntervalMs = 5000;
    private static readonly TimeSpan AimDeadline = TimeSpan.FromSeconds(60);

    public string Name => fault == ParentFault.FanOut ? "kill-fan-out" : "kill-finalize";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => fault == ParentFault.FanOut
        ? "When the server routing messages is killed mid-pass, does each message still get one set of children and end once?"
        : "When the server ending batches is killed mid-pass, does each batch still end once and release its continuation once?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        // A finalizing pass ends every batch whose items finished since the last one. Woken at most once per signal
        // interval, the passes are few and large, so the kill has a unit of work long enough to fall into; at the
        // default half second each pass ended a handful of batches in milliseconds and committed before the kill.
        var extras = fault == ParentFault.Finalize ? new WorkerExtras { SignalIntervalMs = FinalizeSignalIntervalMs } : null;
        if (extras is not null)
        {
            trial.Note($"every worker: ServerTaskSignalInterval {FinalizeSignalIntervalMs} ms");
        }

        await trial.StartWorkerAsync("w1", 4, configure: x => x with { Extras = extras });
        await trial.StartWorkerAsync("w2", 4, configure: x => x with { Extras = extras });
        await trial.StartWorkerAsync("w3", 4, configure: x => x with { Extras = extras });

        // Looks from the first publish to the last child's end for a parent ended while a child of its own still ran.
        await using var watch = ParentWatch.Start(trial);
        List<ExpectedParent> parents;
        TaskKill? kill;
        if (fault == ParentFault.FanOut)
        {
            var messages = await trial.PublishMessagesAsync<FanOutMessage>(Messages, "fan-out");
            parents = [.. messages.Select(x => new ExpectedParent(x, JobKind.Message, State.Completed, JobChildren: 2, Handlers: FanOutHandlers))];
            kill = await trial.KillWhileWritingAsync("MessageRouting", JobKind.Message, State.Enqueued, AimDeadline);
        }
        else
        {
            var (batches, continuations) = await trial.PublishBatchesAsync<BatchItemJob, FollowUpJob>(Batches, ItemsPerBatch, "batch");
            parents =
            [
                .. batches.Select(x => new ExpectedParent(x, JobKind.Batch, State.Completed, JobChildren: ItemsPerBatch, BatchChildren: 1)),
                .. continuations.Select(x => new ExpectedParent(x, JobKind.Batch, State.Completed, JobChildren: 1)),
            ];
            kill = await trial.KillWhileWritingAsync("Orchestration", JobKind.Batch, State.Processing, AimDeadline);
        }

        // Read before recovery or server cleanup touch the dead server's rows.
        var held = kill is null ? [] : await trial.HeldByAsync(kill.Worker);
        if (kill is not null)
        {
            trial.Measure("killed", kill.Worker.Options.Name);
            trial.Measure("writing at kill", kill.Writing.Count);
            trial.Measure("jobs it held", held.Count);
            trial.Note($"recovery lease at the kill: {kill.Lease}");
        }

        var stuck = (await trial.QuiesceAsync(SuiteTimings.RecoveryBound + TimeSpan.FromSeconds(60))).ToList();
        var children = (await trial.DescendantsAsync(parents.Select(x => x.Id)))
            .Where(x => x.Kind == JobKind.Job)
            .Select(x => x.Id)
            .ToList();
        stuck.AddRange(await trial.QuiesceRowsAsync(children, "every child job terminal", SuiteTimings.RecoveryBound));
        var early = await watch.StopAsync();

        var (landed, takeover) = kill is null ? (false, (TimeSpan?)null) : await JudgeAsync(trial, kill);

        return new ScenarioRun(
            [],
            new TrialRules(Control: false, RecoveryExpected: kill is not null, ExplainedOverlapAllowed: false),
            stuck,
            takeover,
            Landing.Checked(landed),
            new ParentPlan(parents, held.ToHashSet()),
            () => Task.FromResult(early));
    }

    // Inside the unit of work, the kill rolled it back: every row it was writing was written again after the kill, by
    // another server. A row whose write is stamped before the kill was committed before it, and the kill missed.
    private async Task<(bool Landed, TimeSpan? Takeover)> JudgeAsync(Trial trial, TaskKill kill)
    {
        var writing = kill.Writing.ToArray();
        List<DateTime> written;
        DateTime? firstAfter;
        if (fault == ParentFault.FanOut)
        {
            written = await trial.QueryAsync(context => context.Set<JobLog>()
                .AsNoTracking()
                .Where(x => EF.Parameter(writing).Contains(x.JobId))
                .Where(x => x.EventType == ParentLedger.Routed)
                .Select(x => x.Timestamp)
                .ToListAsync());
            firstAfter = await trial.QueryAsync(context => context.Set<JobLog>()
                .AsNoTracking()
                .Where(x => x.EventType == ParentLedger.Routed)
                .Where(x => x.Timestamp > kill.KilledAt)
                .MinAsync(x => (DateTime?)x.Timestamp));
        }
        else
        {
            // The Orchestrator stamps a parent it ends with an expiry one JobExpirationTimeout after its own clock.
            var expiry = new WarpConfiguration().JobExpirationTimeout;
            written = (await trial.QueryAsync(context => context.Set<Job>()
                    .AsNoTracking()
                    .Where(x => EF.Parameter(writing).Contains(x.Id))
                    .Where(x => x.ExpireAt != null)
                    .Select(x => x.ExpireAt!.Value)
                    .ToListAsync()))
                .ConvertAll(x => x - expiry);
            var firstExpiry = await trial.QueryAsync(context => context.Set<Job>()
                .AsNoTracking()
                .Where(x => x.Kind == JobKind.Batch)
                .Where(x => x.ExpireAt > kill.KilledAt + expiry)
                .MinAsync(x => x.ExpireAt));
            firstAfter = firstExpiry - expiry;
        }

        var before = written.Count(x => x <= kill.KilledAt);
        var after = written.Count(x => x > kill.KilledAt);
        trial.Measure("rewritten after kill", after);
        trial.Measure("committed before kill", before);
        trial.Note($"of the {writing.Length} rows written at the kill: {after} written again after it, {before} committed before it");
        var takeover = firstAfter - kill.KilledAt;
        trial.Measure("takeover", takeover);

        // Landed only when every row being written at the kill was written again after it and none had committed before.
        return (writing.Length > 0 && after == writing.Length && before == 0, takeover);
    }
}
