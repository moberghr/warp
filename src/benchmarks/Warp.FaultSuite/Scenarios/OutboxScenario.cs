using Microsoft.EntityFrameworkCore;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Effects;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 14. An application process saves an order and stages its job on the same context in one transaction,
/// as the outbox pattern does. A worker runs the jobs; the application drains a queue nobody publishes to, so it runs
/// none.
/// <list type="number">
/// <item>The first application process commits and rolls back transactions in turn, then saves one more and holds it
/// open at the gate; it is killed there, between its save and its commit.</item>
/// <item>A second application process reaches the database through a relay. It saves one transaction and holds it;
/// the relay then drops every reply and the gate opens, so the commit goes out and its answer never comes back. Once
/// the controller sees the order committed, the process is killed: the transaction's outcome is one it never
/// learned.</item>
/// </list>
/// Must hold: a job exists exactly when its order does; a committed transaction's job runs once and ends once; a
/// rolled-back or killed one's job never exists and never runs. The first kill always lands between save and commit
/// (the writer recorded the save and never the end); the second lands only when the order committed while the writer
/// had no answer, and the trial is MISSED when it passes otherwise.
/// </summary>
public sealed class OutboxScenario : IScenario
{
    private const int Transactions = 40;
    private const string IdleQueue = "outbox-application";

    public string Name => "outbox";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => "Does a job staged in an application transaction exist exactly when that transaction committed, a killed one included?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        var journal = new OutboxJournal(Path.Combine(trial.Folder, "effects.db"));
        await journal.EnsureCreatedAsync();
        await trial.StartWorkerAsync("w1", 4);

        var first = await trial.StartWorkerAsync("app1", 1, configure: x => x with { Extras = Application(Transactions) });
        await trial.WaitUntilAsync(
            $"app1 ended {Transactions} transactions and holds one open",
            TimeSpan.FromSeconds(60),
            async () =>
            {
                var own = (await journal.ReadAsync()).Where(x => x.ProcessId == first.Pid).ToList();

                return own.Count(x => x.Outcome is not null) == Transactions
                    && own.Any(x => x.Intent == OutboxIntent.Hold);
            });
        var held = (await journal.ReadAsync()).Single(x => x.ProcessId == first.Pid && x.Intent == OutboxIntent.Hold);
        var visibleBeforeKill = await OrderExistsAsync(trial, held.OrderId);
        await trial.KillAsync(first);
        var heldLanded = !visibleBeforeKill && (await journal.ReadAsync()).Single(x => x.OrderId == held.OrderId).Outcome is null;
        trial.Note($"app1 killed between the save and the commit of order {held.OrderId}: {(heldLanded ? "landed" : "the order was already visible")}");

        var second = await trial.StartWorkerAsync("app2", 1, relayed: true, configure: x => x with { Extras = Application(0) });
        await trial.WaitUntilAsync(
            "app2 holds one transaction open",
            TimeSpan.FromSeconds(60),
            async () => (await journal.ReadAsync()).Any(x => x.ProcessId == second.Pid && x.Intent == OutboxIntent.Hold));
        var doubt = (await journal.ReadAsync()).Single(x => x.ProcessId == second.Pid);
        trial.SetRelay(second, RelayMode.DropToClient);
        trial.Gate.OpenFor(second.Pid);
        trial.Note("app2's gate opened: its commit goes out, its answer is dropped");
        var committed = await WaitForOrderAsync(trial, doubt.OrderId);
        var learned = (await journal.ReadAsync()).Single(x => x.OrderId == doubt.OrderId).Outcome;
        await trial.KillAsync(second);
        var doubtLanded = committed && learned is null;
        trial.Note(doubtLanded
            ? $"order {doubt.OrderId} committed while app2 had no answer, then app2 was killed"
            : $"order {doubt.OrderId}: committed {committed}, app2 recorded '{learned ?? "nothing"}': the in-doubt moment missed");

        var entries = await journal.ReadAsync();
        var orders = await OrdersAsync(trial, [.. entries.Select(x => x.OrderId)]);
        var accepted = entries
            .Where(x => orders.Contains(x.OrderId))
            .Select(x => x.JobId)
            .ToList();
        trial.Measure("committed", entries.Count(x => x.Outcome == OutboxJournal.Committed));
        trial.Measure("rolled back", entries.Count(x => x.Outcome == OutboxJournal.RolledBack));
        trial.Measure("in-doubt order", committed ? "committed" : "absent");
        var stuck = await trial.QuiesceRowsAsync(accepted, "every committed transaction's job terminal", TimeSpan.FromSeconds(60));

        return new ScenarioRun(
            [.. accepted.Select(x => new ExpectedJob(x, State.Completed, JobExposure.Untouched))],
            new TrialRules(Control: false, RecoveryExpected: false, ExplainedOverlapAllowed: false),
            stuck,
            null,
            Landing.Checked(heldLanded && doubtLanded),
            AfterStop: () => ExistsIffCommittedAsync(trial, journal, heldLanded ? held.OrderId : null));
    }

    private static WorkerExtras Application(int transactions) =>
        new() { Queues = [IdleQueue], Outbox = new OutboxPlan(transactions, Holds: 1) };

    private static async Task<bool> WaitForOrderAsync(Trial trial, Guid orderId)
    {
        try
        {
            await trial.WaitUntilAsync("the in-doubt order committed", TimeSpan.FromSeconds(15), () => OrderExistsAsync(trial, orderId));

            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static Task<bool> OrderExistsAsync(Trial trial, Guid orderId) =>
        trial.QueryAsync(context => context.Set<FaultOrder>()
            .AsNoTracking()
            .Where(x => x.Id == orderId)
            .AnyAsync());

    private static async Task<HashSet<Guid>> OrdersAsync(Trial trial, List<Guid> ids) =>
        [
            .. await trial.QueryAsync(context => context.Set<FaultOrder>()
                .AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .Select(x => x.Id)
                .ToListAsync()),
        ];

    // Exists iff committed: an order and its job are there together or not at all; the writer's view agrees where it
    // has one (committed: there; rolled back: not); a job whose transaction did not commit never ran. The transaction
    // killed between its save and its commit never committed, though its writer recorded no outcome: neither row exists.
    private static async Task<IReadOnlyList<LedgerViolation>> ExistsIffCommittedAsync(Trial trial, OutboxJournal journal, Guid? killedBeforeCommit)
    {
        var entries = await journal.ReadAsync();
        var orders = await OrdersAsync(trial, [.. entries.Select(x => x.OrderId)]);
        var jobIds = entries.Select(x => x.JobId).ToList();
        var jobs = (await trial.QueryAsync(context => context.Set<Job>()
                .AsNoTracking()
                .Where(x => jobIds.Contains(x.Id))
                .Select(x => x.Id)
                .ToListAsync()))
            .ToHashSet();
        var ran = (await trial.Effects.ReadAttemptsAsync())
            .Select(x => x.JobId)
            .ToHashSet();
        var violations = new List<LedgerViolation>();
        foreach (var entry in entries)
        {
            var order = orders.Contains(entry.OrderId);
            var job = jobs.Contains(entry.JobId);
            if (order != job)
            {
                violations.Add(new LedgerViolation("L1", entry.JobId, $"outbox: order {(order ? "exists" : "is absent")} but its job {(job ? "exists" : "is absent")}"));
            }

            if (entry.Outcome == OutboxJournal.Committed && !order)
            {
                violations.Add(new LedgerViolation("L1", entry.JobId, "outbox: the writer saw its commit succeed, but the order is absent"));
            }

            if (entry.OrderId == killedBeforeCommit && (order || job))
            {
                violations.Add(new LedgerViolation("L1", entry.JobId, "outbox: the writer was killed before its commit, but its rows exist"));
            }

            if (entry.Outcome == OutboxJournal.RolledBack && (order || job))
            {
                violations.Add(new LedgerViolation("L1", entry.JobId, "outbox: the writer rolled back, but its rows exist"));
            }

            if (!job && ran.Contains(entry.JobId))
            {
                violations.Add(new LedgerViolation("L5", entry.JobId, "outbox: a handler ran for a job whose transaction never committed"));
            }
        }

        return violations;
    }
}
