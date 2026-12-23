using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Jobs;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Processes;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// Scenario 13. A worker listens on an SQS queue (Floci, an emulator, of the trial's own) through a relay; the
/// queue holds a backlog of messages its mapper turns into jobs. The worker is killed after the save that commits a
/// received batch's jobs with their inbox rows and before the acknowledge reaches the queue: the controller holds the
/// inbox table locked so that save waits, discards everything the worker then sends to the queue, releases the lock,
/// sees the save committed, and kills the worker. The batch it saved comes back once its visibility timeout ends;
/// a second worker then drains the queue.
/// <para>
/// Must hold (B1): one job per message: one inbox row per message, each naming a job that exists, no job of the type
/// without one, and the queue empty at the end. The fault's evidence: messages the killed worker had committed came
/// back from the queue (seen by the controller before the second worker starts); otherwise the trial is MISSED.
/// </para>
/// </summary>
public sealed class BridgeKillScenario : IScenario
{
    private const int Messages = 50;

    public string Name => "bridge-kill-before-ack";

    public IReadOnlySet<string> ExpectedViolations { get; } = new HashSet<string>();

    public string Question => "When a listener is killed after it committed a received batch and before it acknowledged it, is each message still one job?";

    public async Task<ScenarioRun> RunAsync(Trial trial)
    {
        await using var queue = await FlociQueue.StartAsync();
        var target = new Uri(queue.ServiceUrl);
        await using var relay = new Relay(target.Host, target.Port);
        var sent = await queue.SendAsync(Messages, BridgeOrderJob.TypeName);
        trial.Note($"sent {sent.Count} messages to {queue.QueueUrl}");

        // The inbox table locked: the listener's first save waits on it, inside its transaction.
        var inbox = await trial.QueryAsync(context => Task.FromResult(WriteProbe.Table<ReceivedMessage>(context).Name));
        var sqlServer = SuiteProvider.Of(trial.ConnectionString) == SuiteProviderKind.SqlServer;
        await using DbConnection lockConnection = sqlServer ? new SqlConnection(trial.ConnectionString) : new NpgsqlConnection(trial.ConnectionString);
        await lockConnection.OpenAsync();
        await using var lockTransaction = await lockConnection.BeginTransactionAsync();
        await using (var lockTable = lockConnection.CreateCommand())
        {
            lockTable.Transaction = lockTransaction;
            // On SQL Server a statement that reads the table, empty or not, takes the hinted lock; TOP 0 would not.
            lockTable.CommandText = sqlServer
                ? $"SELECT count(*) FROM {inbox} WITH (TABLOCKX, HOLDLOCK)"
                : $"LOCK TABLE {inbox} IN EXCLUSIVE MODE";
            await lockTable.ExecuteNonQueryAsync();
        }

        if (sqlServer)
        {
            await using var lockCheck = lockConnection.CreateCommand();
            lockCheck.Transaction = lockTransaction;
            lockCheck.CommandText = $"""
                SELECT count(*) FROM sys.dm_tran_locks
                WHERE request_session_id = @@SPID AND resource_type = 'OBJECT' AND request_mode = 'X'
                  AND request_status = 'GRANT' AND resource_associated_entity_id = OBJECT_ID('{inbox}')
                """;
            if (Convert.ToInt32(await lockCheck.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) != 1)
            {
                throw new InvalidOperationException($"The exclusive lock on {inbox} was not granted.");
            }
        }

        trial.Note("inbox table locked");
        var viaRelay = new UriBuilder(target) { Host = "127.0.0.1", Port = relay.Port }.Uri.ToString().TrimEnd('/');
        var w1 = await trial.StartWorkerAsync("w1", 2, configure: x => x with { Extras = new WorkerExtras { Bridge = new BridgePlan(viaRelay, queue.QueueUrl) } });
        await trial.WaitUntilAsync("w1's save waiting on the inbox lock", TimeSpan.FromSeconds(30), () => WaitingOnAsync(trial, inbox));

        relay.Set(RelayMode.DropToDatabase);
        trial.Note("w1's requests to the queue are discarded from here on");
        await lockTransaction.CommitAsync();
        trial.Note("inbox table released");
        List<string> committed = [];
        await trial.WaitUntilAsync("w1's save committed", TimeSpan.FromSeconds(15), async () =>
        {
            committed = await InboxMessageIdsAsync(trial);

            return committed.Count > 0;
        });
        await trial.KillAsync(w1);
        var killedAt = await trial.DatabaseNowAsync();

        // A job the killed worker had claimed before the kill is the fault's too, also when its handler had not started.
        var held = (await trial.HeldByAsync(w1)).ToHashSet();
        trial.Measure("claimed by w1 at the kill", held.Count);
        trial.Measure("committed, not acknowledged", committed.Count);

        // Nothing listens now: whatever the killed worker left in flight comes back after the visibility timeout.
        await trial.WaitUntilAsync(
            "the visibility timeout passed",
            FlociQueue.VisibilityTimeout + TimeSpan.FromSeconds(30),
            async () => await trial.DatabaseNowAsync() >= killedAt + FlociQueue.VisibilityTimeout + TimeSpan.FromSeconds(1));
        var back = await queue.PeekAsync(Messages, TimeSpan.FromSeconds(15));
        var redelivered = back.Intersect(committed, StringComparer.Ordinal).Count();
        trial.Measure("committed and back from the queue", redelivered);
        trial.Note($"{back.Count} messages visible again, {redelivered} of them committed by w1");

        var deadAt = trial.Deaths.Single(x => x.ProcessId == w1.Pid).DiedAt;
        await trial.StartWorkerAsync("w2", 2, configure: x => x with { Extras = new WorkerExtras { Bridge = new BridgePlan(queue.ServiceUrl, queue.QueueUrl) } });
        var drained = false;
        try
        {
            await trial.WaitUntilAsync("the queue drained into the inbox", TimeSpan.FromSeconds(60), async () =>
            {
                var (inFlight, visible) = await queue.CountAsync();

                return inFlight + visible == 0 && (await InboxMessageIdsAsync(trial)).Count >= Messages;
            });
            drained = true;
        }
        catch (TimeoutException ex)
        {
            trial.Note(ex.Message);
        }

        var jobs = await trial.QueryAsync(context => context.Set<ReceivedMessage>()
            .AsNoTracking()
            .Where(x => x.JobId != null)
            .Select(x => x.JobId!.Value)
            .ToListAsync());
        trial.AcceptCreated(jobs, BridgeAttemptKinds.Bridged);
        var stuck = await trial.QuiesceRowsAsync(jobs, "every bridged job terminal", SuiteTimings.RecoveryBound);
        var (leftInFlight, leftVisible) = await queue.CountAsync();
        var ranOnDead = (await trial.Effects.ReadAttemptsAsync())
            .Where(x => x.ProcessId == w1.Pid)
            .Select(x => x.JobId)
            .ToHashSet();
        ranOnDead.UnionWith(held);
        var expected = jobs.ConvertAll(x => new ExpectedJob(x, State.Completed, ranOnDead.Contains(x) ? JobExposure.Faulted : JobExposure.Untouched));

        return new ScenarioRun(
            expected,
            new TrialRules(Control: false, RecoveryExpected: ranOnDead.Count > 0, ExplainedOverlapAllowed: false),
            stuck,
            null,
            Landing.Checked(redelivered > 0),
            AfterStop: () => OneJobPerMessageAsync(trial, sent, drained, leftInFlight + leftVisible, deadAt));
    }

    // A lock request waiting on the inbox table itself.
    private static Task<bool> WaitingOnAsync(Trial trial, string table) =>
        trial.QueryAsync(async context => await context.Database
            .SqlQueryRaw<int>(
                SuiteProvider.Of(trial.ConnectionString) == SuiteProviderKind.SqlServer
                    ? "SELECT count(*) AS [Value] FROM sys.dm_tran_locks WHERE request_status = 'WAIT' AND resource_database_id = DB_ID() AND resource_type = 'OBJECT' AND resource_associated_entity_id = OBJECT_ID({0})"
                    : "SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE NOT granted AND relation = to_regclass({0})",
                table)
            .SingleAsync() > 0);

    private static Task<List<string>> InboxMessageIdsAsync(Trial trial) =>
        trial.QueryAsync(context => context.Set<ReceivedMessage>()
            .AsNoTracking()
            .Where(x => x.MessageId != null)
            .Select(x => x.MessageId!)
            .ToListAsync());

    private static async Task<IReadOnlyList<LedgerViolation>> OneJobPerMessageAsync(Trial trial, IReadOnlyList<string> sent, bool drained, int left, DateTime deadAt)
    {
        var violations = new List<LedgerViolation>();
        var rows = await trial.QueryAsync(context => context.Set<ReceivedMessage>()
            .AsNoTracking()
            .Select(x =>
                new
                {
                    x.MessageId,
                    x.JobId,
                })
            .ToListAsync());
        var jobs = await trial.QueryAsync(context => context.Set<Warp.Core.Entities.Job>()
            .AsNoTracking()
            .Where(x => x.Type != null)
            .Where(x => x.Type!.Contains(nameof(BridgeOrderJob)))
            .Select(x => x.Id)
            .ToListAsync());
        var jobSet = jobs.ToHashSet();
        foreach (var message in sent)
        {
            var count = rows.Count(x => string.Equals(x.MessageId, message, StringComparison.Ordinal));
            if (count != 1)
            {
                violations.Add(new LedgerViolation("B1", null, $"message {message}: {count} inbox rows, expected exactly one"));
            }
        }

        foreach (var row in rows.Where(x => x.JobId is null || !jobSet.Contains(x.JobId.Value)))
        {
            violations.Add(new LedgerViolation("B1", row.JobId, $"message {row.MessageId}: its inbox row names no existing job"));
        }

        // One message, one job: no job may be named by two inbox rows.
        foreach (var shared in rows.Where(x => x.JobId is not null).GroupBy(x => x.JobId!.Value).Where(x => x.Count() > 1))
        {
            violations.Add(new LedgerViolation("B1", shared.Key, $"{shared.Count()} inbox rows name this job: two messages became one job"));
        }

        var named = rows
            .Where(x => x.JobId is not null)
            .Select(x => x.JobId!.Value)
            .ToHashSet();
        foreach (var orphan in jobs.Where(x => !named.Contains(x)))
        {
            violations.Add(new LedgerViolation("B1", orphan, "a bridged job no inbox row names: one message became two jobs"));
        }

        if (!drained || left > 0)
        {
            violations.Add(new LedgerViolation("B1", null, $"{left} messages left at the queue after the drain (w1 died at {deadAt:HH:mm:ss.fff})"));
        }

        return violations;
    }
}
