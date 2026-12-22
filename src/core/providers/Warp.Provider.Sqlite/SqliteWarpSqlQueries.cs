using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;

namespace Warp.Provider.Sqlite;

/// <summary>
/// SQLite SQL for Warp's job claim, completion, keep-alive, heartbeat and cluster-task statements. SQL templates are
/// built once from the EF model and cached on this singleton.
/// <para>
/// SQLite has ONE writer at a time and no row locks, which removes most of what the other providers' SQL is about:
/// a write transaction (Microsoft.Data.Sqlite begins every transaction with <c>BEGIN IMMEDIATE</c>) holds the whole
/// database until it ends, so a claim cannot race another claim, and a row read inside a write transaction cannot
/// change under it. The <c>LockXAsync</c> members are therefore plain tracked reads that rely on the caller's
/// transaction, and statements that are two or more here run in one transaction.
/// </para>
/// <para>
/// Storage: Microsoft.Data.Sqlite stores a <see cref="Guid"/> as upper-case text and a <see cref="DateTime"/> as
/// text in the form <c>yyyy-MM-dd HH:mm:ss.FFFFFFF</c>. Values are bound as parameters, so the driver writes them as
/// EF does; the JSON rows built here use those exact forms (<see cref="GuidText"/>, <see cref="DateTimeText"/>), or a
/// join on them would match nothing.
/// </para>
/// <para>
/// Time: every process is on one host, so the host's clock is the database's clock (rule 2.20). Where the other
/// providers read the database's clock inside a statement (the heartbeat, the cluster tasks), this reads the system
/// clock once per call and passes it in as a parameter, never the DI-registered <see cref="TimeProvider"/> (tests
/// replace that one, and the database's clock on the other providers stays real).
/// </para>
/// </summary>
internal sealed class SqliteWarpSqlQueries<TContext> : IWarpSqlQueries<TContext>
    where TContext : DbContext
{
    // A version-4 UUID per row, in the upper-case text EF stores a Guid as. randomblob() and random() are evaluated
    // for every row an UPDATE touches, so every claimed row gets its own run id, as gen_random_uuid() / NEWID() give.
    private const string NewRunId =
        "(hex(randomblob(4)) || '-' || hex(randomblob(2)) || '-4' || substr(hex(randomblob(2)), 2) || '-' || " +
        "substr('89AB', 1 + (random() & 3), 1) || substr(hex(randomblob(2)), 2) || '-' || hex(randomblob(6)))";

    private const string DateTimeFormat = @"yyyy\-MM\-dd HH\:mm\:ss.FFFFFFF";

    private readonly TimeProvider _databaseClock;
    private readonly int _leaseTtlSeconds;

    private readonly string _claimEnqueuedJobsSql;
    private readonly string _claimEnqueuedJobsFromSql;
    private readonly string _claimEnqueuedMessagesSql;
    private readonly string _completeJobsSql;
    private readonly string _insertCompletedLogsSql;
    private readonly string _renewRunningJobsSql;
    private readonly string _activateScheduledJobsSql;
    private readonly string _heartbeatServerSql;
    private readonly string _heartbeatInstancesSql;
    private readonly string _heartbeatLeasesSql;
    private readonly string _heartbeatGroupsSql;

    // The cluster-wide task statements (rule 6.23), built from the model on first use. A benign double-compute
    // under a race is harmless.
    private SqliteClusterTaskSql? _clusterTaskSql;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteWarpSqlQueries{TContext}"/> class, on the system clock.
    /// </summary>
    /// <param name="names">The resolved table and column names.</param>
    public SqliteWarpSqlQueries(WarpJobTableNames names)
        : this(names, TimeProvider.System)
    {
    }

    // The clock that stands in for the database's own: the system clock in production (see the type remarks).
    internal SqliteWarpSqlQueries(WarpJobTableNames names, TimeProvider databaseClock)
    {
        ArgumentNullException.ThrowIfNull(names);

        _databaseClock = databaseClock;
        _leaseTtlSeconds = names.LeaseTtlSeconds;

        var table = SqliteNames.Quote(names.Table);
        var id = SqliteNames.Quote(names.Id);
        var kind = SqliteNames.Quote(names.Kind);
        var state = SqliteNames.Quote(names.CurrentState);
        var queue = SqliteNames.Quote(names.Queue);
        var schedule = SqliteNames.Quote(names.ScheduleTime);
        var worker = SqliteNames.Quote(names.CurrentWorkerId);
        var keepAlive = SqliteNames.Quote(names.LastKeepAlive);
        var runId = SqliteNames.Quote(names.RunId);
        var cancellation = SqliteNames.Quote(names.CancellationMode);

        // The claim (rule 6.9): one statement per queue with a SCALAR queue predicate, and the state compared to an
        // integer LITERAL so the partial claim index (rule 6.15) applies, as on the other providers. Atomic because
        // the statement holds the database's write lock from the read of the candidates to the update: there is no
        // other claimer to skip. SQLite evaluates the IN list once, so LIMIT bounds the rows updated. RETURNING *
        // gives the post-update rows back to JobRowQuery; their order is not the schedule order, so
        // ClaimFromQueueAsync sorts them.
        string Claim(string watermark) => $@"
            UPDATE {table}
            SET {state} = {(int)State.Processing},
                {worker} = {{0}},
                {keepAlive} = {{1}},
                {runId} = {NewRunId}
            WHERE {id} IN (
                SELECT {id}
                FROM {table}
                WHERE {kind} = {(int)JobKind.Job}
                  AND {state} = {(int)State.Enqueued}
                  AND {queue} = {{2}}{watermark}
                ORDER BY {schedule}
                LIMIT {{3}})
            RETURNING *";

        _claimEnqueuedJobsSql = Claim(string.Empty);

        // The same claim starting at a watermark (rule 6.16).
        _claimEnqueuedJobsFromSql = Claim($@"
                  AND {schedule} >= {{4}}");

        // The message router's batch claim, the same shape.
        _claimEnqueuedMessagesSql = $@"
            UPDATE {table}
            SET {state} = {(int)State.Processing}
            WHERE {id} IN (
                SELECT {id}
                FROM {table}
                WHERE {kind} = {(int)JobKind.Message}
                  AND {state} = {(int)State.Enqueued}
                ORDER BY {queue}, {schedule}
                LIMIT {{0}})
            RETURNING *";

        // The batched completion (rule 6.13), the nine columns finalization assigns (rule 6.10) and nothing else,
        // fed by a JSON document (SQLite has no array parameters). A row is written only while it is still
        // Processing and still this run's (JobRunOwner): the run's own run id (IS is SQLite's null-safe equality),
        // and renewed by its worker or exactly as its claim left it. A job deleted while it ran is written only as
        // Completed or Deleted (#490), one cancelled while it ran also as Failed (rule 8.5): any other completion is
        // refused, and the caller sends it again as the request asks.
        // The log rows follow in a second statement, only for the jobs this one wrote, in the same transaction
        // (CompleteJobsAsync).
        var log = names.JobLog ?? throw new InvalidOperationException("The JobLog table names were not resolved from the model.");
        _completeJobsSql = $@"
            UPDATE {table} AS t
            SET {state} = c.s,
                {cancellation} = c.c,
                {worker} = c.w,
                {keepAlive} = c.k,
                {SqliteNames.Quote(names.ExpireAt)} = c.e,
                {SqliteNames.Quote(names.HandlerType)} = c.h,
                {schedule} = c.d,
                {SqliteNames.Quote(names.Metadata)} = c.m,
                {runId} = NULL
            FROM (
                SELECT json_extract(value, '$.i') AS i, json_extract(value, '$.s') AS s, json_extract(value, '$.c') AS c,
                       json_extract(value, '$.w') AS w, json_extract(value, '$.k') AS k, json_extract(value, '$.e') AS e,
                       json_extract(value, '$.h') AS h, json_extract(value, '$.d') AS d, json_extract(value, '$.m') AS m,
                       json_extract(value, '$.o') AS o, json_extract(value, '$.b') AS b, json_extract(value, '$.a') AS a,
                       json_extract(value, '$.r') AS r
                FROM json_each(@jobs)) AS c
            WHERE t.{id} = c.i
              AND t.{state} = {(int)State.Processing}
              AND t.{runId} IS c.r
              AND (t.{worker} = c.o
                   OR (t.{worker} = c.b AND t.{keepAlive} = c.a))
              AND (t.{cancellation} = {(int)CancellationMode.None}
                   OR c.s IN ({(int)State.Completed}, {(int)State.Deleted})
                   OR (t.{cancellation} = {(int)CancellationMode.GracefulFail} AND c.s = {(int)State.Failed}))
            RETURNING {id}";

        _insertCompletedLogsSql = $@"
            INSERT INTO {SqliteNames.Quote(log.Table)} (
                {SqliteNames.Quote(log.Id)}, {SqliteNames.Quote(log.JobId)}, {SqliteNames.Quote(log.EventType)},
                {SqliteNames.Quote(log.Timestamp)}, {SqliteNames.Quote(log.Level)}, {SqliteNames.Quote(log.Message)},
                {SqliteNames.Quote(log.Exception)}, {SqliteNames.Quote(log.DurationMs)}, {SqliteNames.Quote(log.WorkerId)},
                {SqliteNames.Quote(log.Name)}, {SqliteNames.Quote(log.Value)})
            SELECT json_extract(value, '$.i'), json_extract(value, '$.j'), json_extract(value, '$.e'),
                   json_extract(value, '$.t'), json_extract(value, '$.l'), json_extract(value, '$.m'),
                   json_extract(value, '$.x'), json_extract(value, '$.d'), json_extract(value, '$.w'),
                   json_extract(value, '$.n'), json_extract(value, '$.v')
            FROM json_each(@logs)
            WHERE json_extract(value, '$.j') IN (SELECT value FROM json_each(@done))";

        // One keep-alive for every job a worker group is running (rule 6.14), with the completion's run-ownership
        // predicate. The rows are aliased beat.
        _renewRunningJobsSql = $@"
            UPDATE {table} AS t
            SET {keepAlive} = @now,
                {worker} = beat.w
            FROM (
                SELECT json_extract(value, '$.i') AS i, json_extract(value, '$.w') AS w, json_extract(value, '$.b') AS b,
                       json_extract(value, '$.a') AS a, json_extract(value, '$.r') AS r
                FROM json_each(@beats)) AS beat
            WHERE t.{id} = beat.i
              AND t.{state} = {(int)State.Processing}
              AND t.{runId} IS beat.r
              AND (t.{worker} = beat.w
                   OR (t.{worker} = beat.b AND t.{keepAlive} = beat.a))
            RETURNING {id} AS ""Id"", {cancellation} AS ""Mode"", {runId} AS ""Run""";

        // Flips due Scheduled rows to Enqueued and returns (Id, Queue, ScheduleTime); ScheduleTime is unchanged.
        // At most @limit rows a pass, oldest ScheduleTime first (rule 2.8), as on the other providers.
        _activateScheduledJobsSql = $@"
            UPDATE {table}
            SET {state} = {(int)State.Enqueued}
            WHERE {id} IN (
                SELECT {id}
                FROM {table}
                WHERE {state} = {(int)State.Scheduled}
                  AND {schedule} <= @now
                ORDER BY {schedule}
                LIMIT @limit)
            RETURNING {id}, {queue}, {schedule}";

        // The heartbeat: four statements in one transaction (HeartbeatAsync), where the other providers fold them into
        // one. @written is the time written, the database's (here the host's, rule 2.20). @leaseUntil is
        // @written plus the lease TTL.
        var serverTable = SqliteNames.Quote(names.ServerTable);
        _heartbeatServerSql = $@"
            UPDATE {serverTable}
            SET {SqliteNames.Quote(names.ServerLastHeartbeatTime)} = @written,
                {SqliteNames.Quote(names.ServerClockOffsetMs)} = @offsetMs,
                {SqliteNames.Quote(names.ServerMemoryWorkingSetBytes)} = COALESCE(@memory, {SqliteNames.Quote(names.ServerMemoryWorkingSetBytes)}),
                {SqliteNames.Quote(names.ServerCpuUsagePercent)} = COALESCE(@cpu, {SqliteNames.Quote(names.ServerCpuUsagePercent)})
            WHERE {SqliteNames.Quote(names.ServerId)} = @server
            RETURNING {SqliteNames.Quote(names.ServerPausedAt)}";

        _heartbeatInstancesSql = $@"
            UPDATE {SqliteNames.Quote(names.BackgroundServiceInstanceTable)}
            SET {Required(names.BackgroundServiceInstanceLastHeartbeatAt, "BackgroundServiceInstance.LastHeartbeatAt")} = @written
            WHERE {Required(names.BackgroundServiceInstanceServerId, "BackgroundServiceInstance.ServerId")} = @server";

        var leaseExpires = Required(names.BackgroundServiceLeaseExpiresAt, "BackgroundServiceLease.LeaseExpiresAt");
        _heartbeatLeasesSql = $@"
            UPDATE {SqliteNames.Quote(names.BackgroundServiceLeaseTable)}
            SET {leaseExpires} = @leaseUntil
            WHERE {Required(names.BackgroundServiceLeaseHolderServerId, "BackgroundServiceLease.HolderServerId")} = @server
              AND {leaseExpires} > @written
            RETURNING {Required(names.BackgroundServiceLeaseServiceName, "BackgroundServiceLease.ServiceName")}";

        _heartbeatGroupsSql = $@"
            SELECT {SqliteNames.Quote(names.WorkerGroupId)}, {SqliteNames.Quote(names.WorkerGroupPausedAt)}
            FROM {SqliteNames.Quote(names.WorkerGroupTable)}
            WHERE {SqliteNames.Quote(names.WorkerGroupServerId)} = @server";
    }

    /// <summary>
    /// Claims up to <paramref name="limit"/> enqueued jobs, one statement per queue. Mirrors
    /// <c>PostgresWarpSqlQueries.ClaimEnqueuedJobsAsync</c> exactly — see its remarks for why the queue predicate is
    /// scalar, and for the ordering and per-statement-transaction consequences, all of which apply here.
    /// </summary>
    /// <param name="context">The context whose connection the claim runs on.</param>
    /// <param name="queues">The queues to claim from.</param>
    /// <param name="workerId">The claiming worker.</param>
    /// <param name="now">The claim time, stamped as the keep-alive.</param>
    /// <param name="limit">The most jobs to claim.</param>
    /// <param name="watermark">The dispatcher's watermark, or null.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The claimed jobs, oldest first within each queue.</returns>
    public async Task<List<Job>> ClaimEnqueuedJobsAsync(
        DbContext context,
        string[] queues,
        Guid workerId,
        DateTime now,
        int limit,
        ClaimWatermark? watermark,
        CancellationToken ct)
    {
        // The token stops the claim only where stopping loses nothing: while the connection opens, while a queue's
        // statement waits for the write gate, and between two queues' statements, which returns what the claim has taken
        // so far. A statement and the read of its rows run to their end: cancelled there, a statement that had committed
        // left its rows Processing with nobody knowing them, until stale recovery. Opened here, the connection serves
        // every queue's statement; one the caller's context already had open stays open (EF closes only what it opened,
        // at its last close).
        await context.Database.OpenConnectionAsync(ct);
        try
        {
            if (queues.Length == 1)
            {
                return ct.IsCancellationRequested
                    ? []
                    : await ClaimGatedAsync(context, queues[0], workerId, now, limit, watermark, ct);
            }

            var ordered = queues.OrderBy(x => x, StringComparer.Ordinal);
            var claimed = new List<Job>(limit);
            var ran = false;

            foreach (var queue in ordered)
            {
                var remaining = limit - claimed.Count;
                if (remaining <= 0 || ct.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    claimed.AddRange(await ClaimGatedAsync(context, queue, workerId, now, remaining, watermark, ct));
                    ran = true;
                }
                catch (OperationCanceledException) when (ran)
                {
                    // Stopped while waiting for the gate after a statement has run: nothing of this queue was claimed, and
                    // the contract throws only before the first statement, so what was taken so far (maybe nothing) is
                    // returned.
                    break;
                }
            }

            return claimed;
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    public async Task<List<Job>> ClaimEnqueuedMessagesAsync(DbContext context, int limit, CancellationToken ct)
    {
        return await context.Set<Job>()
            .FromSqlRaw(_claimEnqueuedMessagesSql, limit)
            .ToListAsync(ct);
    }

    // SKIP LOCKED has nothing to skip: inside the caller's write transaction no other writer runs.
    public async Task<List<Job>> LockStaleProcessingJobsAsync(DbContext context, DateTime cutoff, CancellationToken ct)
    {
        RequireTransaction(context, nameof(LockStaleProcessingJobsAsync));

        return await context.Set<Job>()
            .Where(x => x.Kind == JobKind.Job)
            .Where(x => x.CurrentState == State.Processing)
            .Where(x => x.LastKeepAlive != null)
            .Where(x => x.LastKeepAlive < cutoff)
            .ToListAsync(ct);
    }

    public async Task<Job?> LockJobByIdWaitAsync(DbContext context, Guid jobId, CancellationToken ct)
    {
        RequireTransaction(context, nameof(LockJobByIdWaitAsync));

        return await context.Set<Job>()
            .Where(x => x.Id == jobId)
            .FirstOrDefaultAsync(ct);
    }

    // The caller's write transaction already holds every row; there is no lock order to fix.
    public Task LockJobsByIdWaitAsync(DbContext context, IReadOnlyList<Guid> jobIds, CancellationToken ct)
    {
        RequireTransaction(context, nameof(LockJobsByIdWaitAsync));

        return Task.CompletedTask;
    }

    public async Task<List<Server>> LockAllServersAsync(DbContext context, CancellationToken ct)
    {
        RequireTransaction(context, nameof(LockAllServersAsync));

        return await context.Set<Server>()
            .ToListAsync(ct);
    }

    public async Task<HeartbeatResult?> HeartbeatAsync(
        DbContext context,
        Guid serverId,
        DateTime now,
        long? memoryBytes,
        double? cpuPercent,
        CancellationToken ct)
    {
        var databaseNow = DatabaseNow();

        return await InTransactionAsync(
            context,
            async raw =>
            {
                DateTime? serverPausedAt = null;
                var serverFound = false;
                await ReadAsync(
                    raw,
                    _heartbeatServerSql,
                    [
                        Parameter("@server", serverId),
                        Parameter("@written", databaseNow),
                        Parameter("@offsetMs", (databaseNow - now).TotalMilliseconds),
                        Parameter("@memory", memoryBytes),
                        Parameter("@cpu", cpuPercent),
                    ],
                    x =>
                    {
                        serverFound = true;
                        serverPausedAt = x.IsDBNull(0) ? null : Utc(x.GetDateTime(0));
                    },
                    ct);

                await ReadAsync(
                    raw,
                    _heartbeatInstancesSql,
                    [Parameter("@server", serverId), Parameter("@written", databaseNow)],
                    _ => { },
                    ct);

                var renewedLeases = new List<string>();
                await ReadAsync(
                    raw,
                    _heartbeatLeasesSql,
                    [Parameter("@server", serverId), Parameter("@written", databaseNow), Parameter("@leaseUntil", databaseNow.AddSeconds(_leaseTtlSeconds))],
                    x => renewedLeases.Add(x.GetString(0)),
                    ct);

                var groupPaused = new Dictionary<Guid, bool>();
                await ReadAsync(
                    raw,
                    _heartbeatGroupsSql,
                    [Parameter("@server", serverId)],
                    x => groupPaused[x.GetGuid(0)] = !x.IsDBNull(1),
                    ct);

                return serverFound
                    ? new HeartbeatResult(serverPausedAt, groupPaused, renewedLeases) { DatabaseUtcNow = databaseNow }
                    : null;
            },
            ct);
    }

    public async Task<List<(Guid Id, string Queue, DateTime ScheduleTime)>> ActivateScheduledJobsAsync(
        DbContext context,
        DateTime now,
        int limit,
        CancellationToken ct)
    {
        var activated = new List<(Guid Id, string Queue, DateTime ScheduleTime)>();
        await OnConnectionAsync(
            context,
            raw => ReadAsync(
                raw,
                _activateScheduledJobsSql,
                [Parameter("@now", now), Parameter("@limit", limit)],
                x => activated.Add((x.GetGuid(0), x.GetString(1), Utc(x.GetDateTime(2)))),
                ct),
            ct);

        return activated;
    }

    public async Task<BackgroundServiceLease?> LockLeaseByServiceNameAsync(
        DbContext context,
        string serviceName,
        CancellationToken ct)
    {
        RequireTransaction(context, nameof(LockLeaseByServiceNameAsync));

        return await context.Set<BackgroundServiceLease>()
            .Where(x => x.ServiceName == serviceName)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<BackgroundServiceDefinition?> LockDefinitionByServiceNameAsync(
        DbContext context,
        string serviceName,
        CancellationToken ct)
    {
        RequireTransaction(context, nameof(LockDefinitionByServiceNameAsync));

        return await context.Set<BackgroundServiceDefinition>()
            .Where(x => x.Name == serviceName)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Runs <paramref name="work"/> in a write transaction under <paramref name="lockKey"/> and commits it.
    /// <para>
    /// The lock is keyed, as <c>pg_try_advisory_xact_lock</c> and <c>sp_getapplock</c> are: it is "held by another
    /// caller" only while another <c>RunUnderTransactionLockAsync</c> in this process holds the same key, and then this
    /// returns <c>(false, default)</c> at once without running the work (Core's <c>TransactionLock</c> retries). A
    /// caller in another process on the same key holds the database's write lock for its whole transaction, so this
    /// one's <c>BEGIN</c> waits for it and the two still run one after the other.
    /// </para>
    /// <para>
    /// Any other writer is not the lock. The transaction waits for the write lock behind it, asynchronously behind
    /// Warp's own writers in this process (<see cref="SqliteWriteGate"/>), instead of answering false: a
    /// <c>false</c> for unrelated write traffic would tell a caller that somebody else holds its key whenever a claim
    /// or a flush was writing at that instant.
    /// </para>
    /// </summary>
    /// <typeparam name="T">The work's result.</typeparam>
    /// <param name="context">The context the transaction is opened on.</param>
    /// <param name="lockKey">The key; held by one caller in this process at a time.</param>
    /// <param name="work">The work, on <paramref name="context"/>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>(true, result)</c> when the work ran and committed; <c>(false, default)</c> when another caller in this process held the key.</returns>
    public async Task<(bool LockHeld, T? Result)> RunUnderTransactionLockAsync<T>(
        DbContext context,
        string lockKey,
        Func<DbContext, CancellationToken, Task<T>> work,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);

        var gate = SqliteWriteGate.For(context.Database.GetDbConnection().ConnectionString);
        if (gate is not null && !gate.TryHoldKey(lockKey))
        {
            return (false, default);
        }

        try
        {
            await using var tx = await context.Database.BeginTransactionAsync(ct);
            try
            {
                var result = await work(context, ct);
                await tx.CommitAsync(ct);

                return (true, result);
            }
            catch
            {
                await tx.RollbackAsync(ct);
                throw;
            }
        }
        finally
        {
            gate?.ReleaseKey(lockKey);
        }
    }

    public async Task<RateLimitBucket?> LockRateLimitBucketByKeyAsync(DbContext context, string key, CancellationToken ct)
    {
        RequireTransaction(context, nameof(LockRateLimitBucketByKeyAsync));

        return await context.Set<RateLimitBucket>()
            .Where(x => x.Name == key)
            .FirstOrDefaultAsync(ct);
    }

    // Two statements (the update, then the log rows of the jobs it wrote), so without the caller's transaction it
    // takes one of its own, as on SQL Server: a flush commits whole.
    public async Task<IReadOnlyCollection<Guid>> CompleteJobsAsync(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct)
    {
        if (jobs.Count == 0)
        {
            return [];
        }

        return await InTransactionAsync(
            context,
            async raw =>
            {
                var written = new List<Guid>(jobs.Count);
                var done = new List<string>(jobs.Count);
                await ReadAsync(
                    raw,
                    _completeJobsSql,
                    [Parameter("@jobs", WriteJson([.. jobs.Select((x, i) => (Job: x, Owner: owners[i]))], WriteJob))],
                    x =>
                    {
                        done.Add(x.GetString(0));
                        written.Add(x.GetGuid(0));
                    },
                    ct);

                if (written.Count > 0 && logs.Count > 0)
                {
                    await ReadAsync(
                        raw,
                        _insertCompletedLogsSql,
                        [Parameter("@logs", WriteJson(logs, WriteLog)), Parameter("@done", JsonSerializer.Serialize(done))],
                        _ => { },
                        ct);
                }

                return (IReadOnlyCollection<Guid>)written;
            },
            ct);
    }

    public async Task<IReadOnlyCollection<Guid>> RenewRunningJobsAsync(
        DbContext context,
        IReadOnlyList<JobRunOwner> runs,
        DateTime now,
        CancellationToken ct)
    {
        var cancelled = await RenewRunningJobsWithModeAsync(context, runs, now, ct);

        return [.. cancelled.Select(x => x.JobId)];
    }

    public async Task<IReadOnlyCollection<RunningJobCancellation>> RenewRunningJobsWithModeAsync(
        DbContext context,
        IReadOnlyList<JobRunOwner> runs,
        DateTime now,
        CancellationToken ct) =>
        (await RenewRunningJobsAndReportAsync(context, runs, now, ct)).Cancellations;

    // Through EF's raw-SQL query, not a bare command: it runs on the context's connection and in its transaction
    // like any other statement, and EF's command interceptors see it, which is how a test makes one renewal fail.
    public async Task<RunningJobRenewal> RenewRunningJobsAndReportAsync(
        DbContext context,
        IReadOnlyList<JobRunOwner> runs,
        DateTime now,
        CancellationToken ct)
    {
        if (runs.Count == 0)
        {
            return new RunningJobRenewal([], []);
        }

        var json = WriteJson(runs, static (writer, run) =>
        {
            writer.WriteString("i", GuidText(run.JobId));
            writer.WriteString("w", GuidText(run.WorkerId));
            WriteNullable(writer, "b", run.ClaimedBy);
            WriteNullable(writer, "a", run.ClaimedKeepAlive);
            WriteNullable(writer, "r", run.RunId);
        });

        var renewed = await context.Database
            .SqlQueryRaw<RenewedJob>(_renewRunningJobsSql, Parameter("@beats", json), Parameter("@now", now))
            .ToListAsync(ct);

        // The statement returns every row it renewed, with its run id, whatever its mode: the runs it did not return
        // no longer hold their row (rule 6.14), read from the same statement. By run, as two runs of one job can be sent.
        // NotRenewed keeps its job-level meaning: a job none of whose runs was renewed.
        var renewedRuns = renewed.Select(x => (x.Id, x.Run)).ToHashSet();
        var renewedIds = renewed.Select(x => x.Id).ToHashSet();

        return new RunningJobRenewal(
            [
                .. renewed
                    .Where(x => x.Mode != (int)CancellationMode.None)
                    .Select(x => new RunningJobCancellation(x.Id, (CancellationMode)x.Mode)),
            ],
            [.. runs.Where(x => !renewedIds.Contains(x.JobId)).Select(x => x.JobId)])
        {
            NotRenewedRuns = [.. runs.Where(x => !renewedRuns.Contains((x.JobId, x.RunId)))],
        };
    }

    public async Task<ClusterTaskClaims> ClaimClusterTasksAsync(
        DbContext context,
        IReadOnlyList<string> names,
        Guid serverId,
        TimeSpan liveWindow,
        CancellationToken ct)
    {
        if (names.Count == 0)
        {
            return new ClusterTaskClaims([]);
        }

        var sql = ClusterTaskSql(context);
        var now = DatabaseNow();
        var namesJson = JsonSerializer.Serialize(names);

        return await InTransactionAsync(
            context,
            async raw =>
            {
                var scheduled = new Dictionary<string, bool>(StringComparer.Ordinal);
                await ReadAsync(
                    raw,
                    sql.Due,
                    [Parameter("@names", namesJson), Parameter("@now", now)],
                    x => scheduled[x.GetString(0)] = x.GetBoolean(1),
                    ct);

                if (scheduled.Count > 0)
                {
                    await ReadAsync(
                        raw,
                        sql.Claim,
                        [
                            Parameter("@due", JsonSerializer.Serialize(scheduled.Keys)),
                            Parameter("@server", serverId),
                            .. ClockParameters(now),
                        ],
                        _ => { },
                        ct);
                }

                var tasks = new List<ClusterTaskState>(names.Count);
                var others = false;
                await ReadAsync(
                    raw,
                    sql.Report,
                    [
                        Parameter("@names", namesJson),
                        Parameter("@server", serverId),
                        Parameter("@liveSince", now - liveWindow),
                    ],
                    x =>
                    {
                        var name = x.GetString(0);
                        var next = x.GetDateTime(1);
                        var claimed = scheduled.TryGetValue(name, out var dueBySchedule);

                        // A claimed task is next due at the run the claim set; one not claimed, at its next run or
                        // when its lease ends, whichever is later.
                        var dueAt = !claimed && !x.IsDBNull(2) && x.GetDateTime(2) > next ? x.GetDateTime(2) : next;
                        tasks.Add(new ClusterTaskState(name, claimed, dueAt - now) { Scheduled = claimed && dueBySchedule });
                        others |= x.GetBoolean(3);
                    },
                    ct);

                return new ClusterTaskClaims(tasks) { OtherServersAlive = others };
            },
            ct);
    }

    public async Task<bool> RequestClusterTaskRunAsync(DbContext context, string name, Guid serverId, CancellationToken ct)
    {
        var sql = ClusterTaskSql(context);
        var now = DatabaseNow();

        return await InTransactionAsync(
            context,
            async raw =>
            {
                var claimed = false;
                await ReadAsync(
                    raw,
                    sql.Request,
                    [Parameter("@name", name), Parameter("@server", serverId), .. ClockParameters(now)],
                    _ => claimed = true,
                    ct);

                if (!claimed)
                {
                    await ReadAsync(raw, sql.RequestMark, [Parameter("@name", name), Parameter("@now", now)], _ => { }, ct);
                }

                return claimed;
            },
            ct);
    }

    public async Task<bool> RenewClusterTaskLeaseAsync(DbContext context, string name, Guid serverId, CancellationToken ct)
    {
        var sql = ClusterTaskSql(context);
        var renewed = false;
        await OnConnectionAsync(
            context,
            raw => ReadAsync(
                raw,
                sql.Renew,
                [Parameter("@name", name), Parameter("@server", serverId), Parameter("@nowMs", UnixMilliseconds(DatabaseNow()))],
                _ => renewed = true,
                ct),
            ct);

        return renewed;
    }

    public async Task<bool> CompleteClusterTaskAsync(DbContext context, ClusterTaskCompletion completion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(completion);

        var sql = ClusterTaskSql(context);
        var now = DatabaseNow();
        var dueNow = false;
        await OnConnectionAsync(
            context,
            raw => ReadAsync(
                raw,
                sql.Complete,
                [
                    Parameter("@name", completion.Name),
                    Parameter("@server", completion.ServerId),
                    Parameter("@didWork", completion.DidWork),
                    Parameter("@rerun", completion.Rerun),
                    Parameter("@record", completion.Record),
                    Parameter("@status", completion.Status),
                    Parameter("@message", completion.Message),
                    Parameter("@durationMs", completion.DurationMs),
                    Parameter("@now", now),
                    Parameter("@nowMs", UnixMilliseconds(now)),
                ],
                x => dueNow = x.GetBoolean(0),
                ct),
            ct);

        return dueNow;
    }

    public async Task RegisterClusterTasksAsync(DbContext context, IReadOnlyList<ClusterTaskRegistration> tasks, CancellationToken ct)
    {
        if (tasks.Count == 0)
        {
            return;
        }

        var sql = ClusterTaskSql(context);
        var json = JsonSerializer.Serialize(tasks.Select(x => new { n = x.Name, i = x.IntervalSeconds }));
        await OnConnectionAsync(
            context,
            raw => ReadAsync(
                raw,
                sql.Register,
                [Parameter("@tasks", json), Parameter("@epoch", DateTime.UnixEpoch)],
                _ => { },
                ct),
            ct);
    }

    // Upper-case "D" form: what Microsoft.Data.Sqlite writes for a Guid.
    internal static string GuidText(Guid value) => value.ToString("D").ToUpperInvariant();

    // What Microsoft.Data.Sqlite writes for a DateTime (and EF for Warp's DateTime columns): fraction trimmed of
    // trailing zeros, and the point dropped with it when the fraction is zero. Normalised to UTC first, as Warp's pinned
    // converter does on write (rule 5.12), so a local time cannot be compared or stored as if it were UTC.
    internal static string DateTimeText(DateTime value) => Stored(value).ToString(DateTimeFormat, CultureInfo.InvariantCulture);

    private static void RequireTransaction(DbContext context, string member)
    {
        if (context.Database.CurrentTransaction is not null)
        {
            return;
        }

        // On SQLite the caller's write transaction IS the row lock: without one the row could change before the
        // caller writes it back.
        throw new InvalidOperationException(
            $"{member} needs a transaction on SQLite: the caller's write transaction is what locks the row. Begin one before calling it.");
    }

    private static string Required(string? column, string what) =>
        SqliteNames.Quote(column ?? throw new InvalidOperationException($"{what} has no resolved column name."));

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    // What Warp's pinned DateTime converter writes: a UTC value as it is, anything else converted to UTC (WarpStorageTypes).
    private static DateTime Stored(DateTime value) => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();

    private static long UnixMilliseconds(DateTime value) => (long)(value - DateTime.UnixEpoch).TotalMilliseconds;

    private static SqliteParameter[] ClockParameters(DateTime now) =>
    [
        Parameter("@now", now),
        Parameter("@nowMs", UnixMilliseconds(now)),
        Parameter("@nowPlusSecond", now.AddSeconds(1)),
    ];

    // A Guid is bound as text explicitly: the stored form (Microsoft.Data.Sqlite's default binding is the same today). A
    // DateTime is normalised to UTC as Warp's converter normalises what EF writes, so the two compare as text.
    private static SqliteParameter Parameter(string name, object? value) => value switch
    {
        Guid => new SqliteParameter(name, SqliteType.Text) { Value = value },
        DateTime instant => new SqliteParameter(name, Stored(instant)),
        _ => new SqliteParameter(name, value ?? DBNull.Value),
    };

    // Runs on the context's connection, in its current transaction when it has one (a command on a connection with a
    // pending transaction must name it). Every statement sent through it writes, so without the context's transaction it takes Warp's write gate first
    // (SqliteWriteGate): these raw commands do not pass EF's interceptors. One of the two places a Raw handle is made
    // (SqliteRawWriteGuardTests).
    private static async Task OnConnectionAsync(DbContext context, Func<Raw, Task> work, CancellationToken ct)
    {
        await context.Database.OpenConnectionAsync(ct);
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var ambient = (SqliteTransaction?)context.Database.CurrentTransaction?.GetDbTransaction();
        var gate = ambient is null ? SqliteWriteGate.For(connection.ConnectionString) : null;
        var gated = false;
        try
        {
            gated = gate is not null && await gate.AcquireAsync(connection, SqliteWriteGate.Timeout(connection.DefaultTimeout), ct);
            await work(new Raw(connection, ambient));
        }
        finally
        {
            if (gated)
            {
                gate!.Release(connection);
            }

            await context.Database.CloseConnectionAsync();
        }
    }

    // Runs in the context's current transaction, or in one of its own when it has none: work of more than one
    // statement is atomic either way. An uncommitted own transaction is rolled back when disposed. The other place a Raw
    // handle is made, and the only place a transaction is begun on the raw connection (SqliteRawWriteGuardTests).
    private static async Task<T> InTransactionAsync<T>(DbContext context, Func<Raw, Task<T>> work, CancellationToken ct)
    {
        await context.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            if (context.Database.CurrentTransaction?.GetDbTransaction() is SqliteTransaction ambient)
            {
                return await work(new Raw(connection, ambient));
            }

            // A transaction of its own, begun on the raw connection where EF's interceptors do not see it: it takes
            // Warp's write gate itself, and gives it back however the transaction ends.
            var gate = SqliteWriteGate.For(connection.ConnectionString);
            var gated = false;
            try
            {
                gated = gate is not null && await gate.AcquireAsync(connection, SqliteWriteGate.Timeout(connection.DefaultTimeout), ct);
                await using var own = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
                var result = await work(new Raw(connection, own));
                await own.CommitAsync(ct);

                return result;
            }
            finally
            {
                if (gated)
                {
                    gate!.Release(connection);
                }
            }
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    // Reads a statement's rows by position. Not SqlQueryRaw: that maps result columns through the context's naming
    // convention, and the server context (no convention) and an application context (any convention) would need
    // different aliases for the same statement. The only raw command of the provider: it runs on a Raw handle, which only
    // the two gated helpers above make, so a raw write cannot skip Warp's write gate (SqliteRawWriteGuardTests).
    private static async Task ReadAsync(
        Raw raw,
        string sql,
        SqliteParameter[] parameters,
        Action<SqliteDataReader> row,
        CancellationToken ct)
    {
        await using var command = raw.Connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = raw.Transaction;
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            row(reader);
        }
    }

    // One short key per column: these documents are read once by the statement and by nothing else.
    private static string WriteJson<T>(IReadOnlyList<T> rows, Action<Utf8JsonWriter, T> writeRow)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var row in rows)
            {
                writer.WriteStartObject();
                writeRow(writer, row);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static void WriteJob(Utf8JsonWriter writer, (Job Job, JobRunOwner Owner) row)
    {
        var (job, owner) = row;
        writer.WriteString("i", GuidText(job.Id));
        writer.WriteNumber("s", (int)job.CurrentState);
        writer.WriteNumber("c", (int)job.CancellationMode);
        WriteNullable(writer, "w", job.CurrentWorkerId);
        WriteNullable(writer, "k", job.LastKeepAlive);
        WriteNullable(writer, "e", job.ExpireAt);
        writer.WriteString("h", job.HandlerType);
        WriteNullable(writer, "d", job.ScheduleTime);
        writer.WriteString("m", job.Metadata);
        writer.WriteString("o", GuidText(owner.WorkerId));
        WriteNullable(writer, "b", owner.ClaimedBy);
        WriteNullable(writer, "a", owner.ClaimedKeepAlive);
        WriteNullable(writer, "r", owner.RunId);
    }

    private static void WriteLog(Utf8JsonWriter writer, JobLog log)
    {
        writer.WriteString("i", GuidText(log.Id));
        writer.WriteString("j", GuidText(log.JobId));
        writer.WriteString("e", log.EventType);
        WriteNullable(writer, "t", log.Timestamp);
        writer.WriteString("l", log.Level);
        writer.WriteString("m", log.Message);
        writer.WriteString("x", log.Exception);
        if (log.DurationMs is { } duration)
        {
            writer.WriteNumber("d", duration);
        }

        WriteNullable(writer, "w", log.WorkerId);
        writer.WriteString("n", log.Name);
        if (log.Value is { } value)
        {
            writer.WriteNumber("v", value);
        }
    }

    // An absent key reads as NULL in json_extract, so a null is simply not written.
    private static void WriteNullable(Utf8JsonWriter writer, string key, Guid? value)
    {
        if (value is { } id)
        {
            writer.WriteString(key, GuidText(id));
        }
    }

    private static void WriteNullable(Utf8JsonWriter writer, string key, DateTime? value)
    {
        if (value is { } instant)
        {
            writer.WriteString(key, DateTimeText(instant));
        }
    }

    private DateTime DatabaseNow() => _databaseClock.GetUtcNow().UtcDateTime;

    // Built once from the resolved model on first use.
    private SqliteClusterTaskSql ClusterTaskSql(DbContext context) => _clusterTaskSql ??= SqliteClusterTaskSql.Build(context.Model);

    // Takes the write gate under the caller's token (the interceptor would wait for it under the statement's, which is
    // CancellationToken.None: a stop then waited for another writer up to the command timeout), then runs the statement
    // uncancellable. A gate already held for the connection (the caller's transaction) is left to its holder.
    private async Task<List<Job>> ClaimGatedAsync(
        DbContext context,
        string queue,
        Guid workerId,
        DateTime now,
        int limit,
        ClaimWatermark? watermark,
        CancellationToken ct)
    {
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var gate = context.Database.CurrentTransaction is null ? SqliteWriteGate.For(connection.ConnectionString) : null;

        // The timeout the interceptor would wait with: the command's, which EF takes from the context when one is set.
        var timeout = SqliteWriteGate.Timeout(context.Database.GetCommandTimeout() ?? connection.DefaultTimeout);
        var gated = gate is not null && await gate.AcquireAsync(connection, timeout, ct);
        try
        {
            return await ClaimFromQueueAsync(context, queue, workerId, now, limit, watermark, CancellationToken.None);
        }
        finally
        {
            if (gated)
            {
                gate!.Release(connection);
            }
        }
    }

    private async Task<List<Job>> ClaimFromQueueAsync(
        DbContext context,
        string queue,
        Guid workerId,
        DateTime now,
        int limit,
        ClaimWatermark? watermark,
        CancellationToken ct)
    {
        var from = watermark?.StartFor(queue);

        // The same statement and parameters FromSqlRaw would send, without EF's query pipeline around them (JobRowQuery).
        var claimed = from is { } start
            ? await JobRowQuery.ExecuteAsync(context, _claimEnqueuedJobsFromSql, [workerId, now, queue, limit, start], ct)
            : await JobRowQuery.ExecuteAsync(context, _claimEnqueuedJobsSql, [workerId, now, queue, limit], ct);
        watermark?.Record(queue, from, limit, claimed);

        // The inner SELECT picks the OLDEST rows, but UPDATE ... RETURNING gives them back in no particular order.
        // The dispatcher hands a claimed batch to its workers in list order, so they are sorted here, in memory, on
        // the rows already in hand; nothing at all for a single-row claim.
        if (claimed.Count > 1)
        {
            claimed.Sort(static (x, y) => x.ScheduleTime.CompareTo(y.ScheduleTime));
        }

        return claimed;
    }

    // The connection and transaction a raw command runs on. Made only by OnConnectionAsync and InTransactionAsync, which
    // hold Warp's write gate for it.
    private readonly record struct Raw(SqliteConnection Connection, SqliteTransaction? Transaction);

    // One row of the keep-alive statement's result.
    internal sealed class RenewedJob
    {
        public Guid Id { get; set; }

        public int Mode { get; set; }

        public Guid? Run { get; set; }
    }
}
