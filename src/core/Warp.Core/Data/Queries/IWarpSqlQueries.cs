using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;

namespace Warp.Core.Data.Queries;

/// <summary>
/// Provider-specific hand-written SQL for row-locking operations against <see cref="Job"/>.
/// Replaces the legacy <c>RowLockInterceptor</c> — each method returns tracked entities (or in
/// the atomic-claim case, the newly-claimed rows) so callers can continue to compose EF Core
/// state changes + <c>SaveChangesAsync</c> around them.
/// <para>
/// The full-fetch paths (worker + dispatcher) use atomic <c>UPDATE ... RETURNING/OUTPUT</c> so
/// there is no SELECT→UPDATE window. The cold paths (stale recovery, server cleanup, user
/// commands) use <c>SELECT ... FOR UPDATE [SKIP LOCKED]</c> inside the caller's transaction,
/// followed by the caller's own EF-tracked updates.
/// </para>
/// </summary>
public interface IWarpSqlQueries<TContext>
    where TContext : DbContext
{
    /// <summary>
    /// Atomically claims up to <paramref name="limit"/> rows in <c>State=Enqueued</c> matching
    /// any of <paramref name="queues"/>, flipping them to <c>State=Processing</c> and stamping
    /// the worker / timestamp. Uses <c>FOR UPDATE SKIP LOCKED</c> (PG) or
    /// <c>WITH (ROWLOCK, UPDLOCK, READPAST)</c> (SQL Server) so concurrent workers get distinct
    /// rows without contention. Returns the post-update row as a tracked entity.
    /// <para>
    /// With a <paramref name="watermark"/> (the dispatcher's), each queue's claim starts where the
    /// watermark says and records what it took (rule 6.16); without one it reads from the head.
    /// </para>
    /// <para>
    /// <paramref name="ct"/> never abandons committed rows: a cancelled claim returns the rows it has already
    /// committed (checked between queues' statements; each statement and the read of its rows are not cancelled), and
    /// throws <see cref="OperationCanceledException"/> only before its first statement. The worker passes its stopping
    /// token and hands back what it cannot deliver; a claim that threw after committing rows leaves them to stale
    /// recovery.
    /// </para>
    /// </summary>
    Task<List<Job>> ClaimEnqueuedJobsAsync(
        DbContext context,
        string[] queues,
        Guid workerId,
        DateTime now,
        int limit,
        ClaimWatermark? watermark,
        CancellationToken ct);

    /// <summary>
    /// Atomically claims up to <paramref name="limit"/> rows of <c>Kind=Message</c> in
    /// <c>State=Enqueued</c>, flipping them to <c>State=Processing</c> in one round-trip and
    /// returning the post-update rows as tracked entities. Uses <c>FOR NO KEY UPDATE SKIP LOCKED</c>
    /// (PG) / <c>WITH (ROWLOCK, UPDLOCK, READPAST)</c> (SQL Server) so concurrent routers across
    /// servers — when not serialised by the routing advisory lock — would still get distinct rows.
    /// Routing decisions are then made in-memory; child jobs and any state corrections
    /// (no-handler → Failed) commit together in a single <c>SaveChanges</c> at the end of the
    /// caller's batch.
    /// </summary>
    Task<List<Job>> ClaimEnqueuedMessagesAsync(DbContext context, int limit, CancellationToken ct);

    /// <summary>
    /// Locks <c>Kind=Job</c> rows in <c>State=Processing</c> whose <c>LastKeepAlive</c> is older
    /// than <paramref name="cutoff"/> with SKIP LOCKED semantics. Returns tracked entities for
    /// the caller to transition to Enqueued / Failed / Deleted per its recovery policy.
    /// </summary>
    Task<List<Job>> LockStaleProcessingJobsAsync(
        DbContext context,
        DateTime cutoff,
        CancellationToken ct);

    /// <summary>
    /// Locks a single job by ID with a blocking lock (WAIT — no SKIP LOCKED). Used by user-initiated
    /// commands (DeleteJob, RequeueJob) that must find the row and serialize against the worker's
    /// brief keep-alive UPDATEs; SKIP LOCKED would race those updates and falsely report "not found".
    /// </summary>
    Task<Job?> LockJobByIdWaitAsync(DbContext context, Guid jobId, CancellationToken ct);

    /// <summary>
    /// Locks the given jobs with a blocking lock, one primary-key lookup per job, in the order given, and
    /// holds the locks until the ambient transaction ends. For a set-based write that follows in the same
    /// transaction (<c>BulkRequeueJobs</c>): callers that pass their ids sorted take the row locks in one
    /// order whatever plan the database picks for the write itself. Without it, SQL Server could run the
    /// bulk UPDATE through a secondary index on a small table, and two concurrent bulk requeues deadlocked
    /// (one holding the row and wanting the index key, the other the reverse). Ids with no row are skipped.
    /// </summary>
    Task LockJobsByIdWaitAsync(DbContext context, IReadOnlyList<Guid> jobIds, CancellationToken ct);

    /// <summary>
    /// Locks every <see cref="Server"/> row with a blocking lock (WAIT — no SKIP LOCKED).
    /// Used by server cleanup to freeze the set while it decides which servers are stale.
    /// The blocking lock serializes against <c>Heartbeat</c>'s per-row update so we can't
    /// delete a server that just sent a fresh heartbeat.
    /// </summary>
    Task<List<Server>> LockAllServersAsync(DbContext context, CancellationToken ct);

    /// <summary>
    /// Atomic heartbeat: updates <c>last_heartbeat_time</c> / memory / CPU on the server row
    /// AND returns the server's <c>paused_at</c> alongside every worker group's
    /// <c>(id, paused_at)</c> for this server — all in a single round-trip. Replaces three
    /// separate queries (UPDATE + paused_at SELECT + worker_group SELECT) and saves two DB
    /// hops per heartbeat tick (every 3s by default).
    /// <para>
    /// <paramref name="memoryBytes"/> / <paramref name="cpuPercent"/> are nullable — the SQL keeps the
    /// existing column value when either is null (COALESCE / ISNULL). Returns <c>null</c> when
    /// the server row doesn't exist; caller treats this as the "server was cleaned up" signal.
    /// </para>
    /// <para>
    /// Every time the heartbeat writes (the server's and its background-service instances' last
    /// heartbeat, the renewed leases' expiry) is the DATABASE's clock, read once by the statement, so no
    /// server's clock decides whether another server looks alive (#350). <paramref name="now"/> is this
    /// process's own clock reading: the statement stores the database clock minus it as the server's
    /// <c>ClockOffsetMs</c>, and returns the database clock as <see cref="HeartbeatResult.DatabaseUtcNow"/>.
    /// </para>
    /// </summary>
    Task<HeartbeatResult?> HeartbeatAsync(
        DbContext context,
        Guid serverId,
        DateTime now,
        long? memoryBytes,
        double? cpuPercent,
        CancellationToken ct);

    /// <summary>
    /// Atomic activation of due scheduled jobs: flips <c>State.Scheduled</c> rows whose
    /// <c>ScheduleTime</c> has elapsed to <c>State.Enqueued</c> and RETURNS one row per activated
    /// job carrying <c>(Id, Queue, ScheduleTime)</c>. <c>ScheduleTime</c> is the row's existing
    /// value — the UPDATE does not change it — so it documents when the job had been scheduled to
    /// run. Caller deduplicates queues to fire one <c>JobEnqueued</c> notification per distinct
    /// queue, and writes one <c>Activated</c> <see cref="JobLog"/> per Id so operators have a
    /// per-row trail of the Scheduled→Enqueued transition.
    /// <para>
    /// Flips at most <paramref name="limit"/> rows, the oldest <c>ScheduleTime</c> first, so one pass is a
    /// bounded transaction however many rows fell due together; a caller that gets <paramref name="limit"/>
    /// rows back runs again for the rest (rule 2.8). <paramref name="limit"/> must be at least 1: the caller
    /// passes <c>ServerTaskBatchSize</c>, which <c>AddWarpServer</c> checks, and the providers do not check it
    /// again.
    /// </para>
    /// <para>
    /// On PostgreSQL and SQL Server a due row that another transaction holds locked is skipped, and a later
    /// pass takes it. SQLite has no row locks: while another transaction writes, the statement waits for the
    /// database's single write lock, then takes every due row up to the limit.
    /// </para>
    /// </summary>
    Task<List<(Guid Id, string Queue, DateTime ScheduleTime)>> ActivateScheduledJobsAsync(
        DbContext context,
        DateTime now,
        int limit,
        CancellationToken ct);

    /// <summary>
    /// Acquires a row-level write lock on the <c>BackgroundServiceLease</c> row for
    /// <paramref name="serviceName"/> within the caller's open transaction, and returns it as
    /// a tracked entity (or <c>null</c> when no row exists yet). Uses <c>FOR UPDATE</c> (PG) /
    /// <c>WITH (UPDLOCK, ROWLOCK)</c> (SQL Server) so concurrent callers serialise without
    /// a TOCTOU window between the SELECT and the caller's subsequent INSERT/UPDATE.
    /// <para>
    /// Caller must have started a transaction before calling this method.
    /// </para>
    /// </summary>
    Task<BackgroundServiceLease?> LockLeaseByServiceNameAsync(
        DbContext context,
        string serviceName,
        CancellationToken ct);

    /// <summary>
    /// Acquires a row-level write lock on the <c>BackgroundServiceDefinition</c> row for
    /// <paramref name="serviceName"/> within the caller's open transaction, and returns it as
    /// a tracked entity (or <c>null</c> when no row exists yet). Uses <c>FOR UPDATE</c> (PG) /
    /// <c>WITH (UPDLOCK, ROWLOCK)</c> (SQL Server) so concurrent callers serialise without
    /// a TOCTOU window between the SELECT and the caller's subsequent INSERT/UPDATE.
    /// <para>
    /// Caller must have started a transaction before calling this method.
    /// </para>
    /// </summary>
    Task<BackgroundServiceDefinition?> LockDefinitionByServiceNameAsync(
        DbContext context,
        string serviceName,
        CancellationToken ct);

    /// <summary>
    /// Runs <paramref name="work"/> inside a transaction under a transaction-scoped advisory
    /// lock keyed by <paramref name="lockKey"/>. PG uses <c>pg_try_advisory_xact_lock</c>; SQL
    /// Server uses <c>sp_getapplock</c> with <c>@LockOwner='Transaction'</c>. The lock auto-
    /// releases on COMMIT/ROLLBACK so the implementation doesn't need a separate release call —
    /// 3 round-trips collapse into 1 transaction.
    /// <para>
    /// Returns <c>(true, result)</c> when the lock was acquired and the work committed.
    /// Returns <c>(false, default)</c> when another caller already holds the lock — in that
    /// case the transaction is rolled back and no side effects persist. If the work delegate
    /// throws, the transaction is rolled back and the exception propagates.
    /// </para>
    /// <para>
    /// The work delegate receives the same <paramref name="context"/> — its
    /// <c>SaveChangesAsync</c> calls join the outer transaction transparently. Do not call
    /// <c>BeginTransactionAsync</c> from inside the delegate.
    /// </para>
    /// </summary>
    Task<(bool LockHeld, T? Result)> RunUnderTransactionLockAsync<T>(
        DbContext context,
        string lockKey,
        Func<DbContext, CancellationToken, Task<T>> work,
        CancellationToken ct);

    /// <summary>
    /// Acquires a row-level write lock on the <see cref="RateLimitBucket"/> row for
    /// <paramref name="key"/> within the caller's open transaction, returning it as a tracked entity
    /// (or <c>null</c> when no row exists yet). Uses <c>FOR NO KEY UPDATE</c> (PG) /
    /// <c>WITH (UPDLOCK, ROWLOCK)</c> (SQL Server) so concurrent adapter rate-limit lease acquisitions
    /// serialise without a TOCTOU window between the SELECT and the caller's INSERT/UPDATE (§1.4). Used
    /// by the shared adapter rate limiter's token-leasing check-and-increment. Caller must have started a
    /// transaction before calling this method.
    /// </summary>
    Task<RateLimitBucket?> LockRateLimitBucketByKeyAsync(DbContext context, string key, CancellationToken ct);

    /// <summary>
    /// Writes a batch of finished jobs in one set-based statement (rule 6.13): the columns finalization
    /// assigns (<c>CurrentState</c>, <c>CancellationMode</c>, <c>CurrentWorkerId</c>,
    /// <c>LastKeepAlive</c>, <c>ExpireAt</c>, <c>HandlerType</c>, <c>ScheduleTime</c>, <c>Metadata</c>),
    /// taken from each <paramref name="jobs"/> entry, and the <paramref name="logs"/> rows of the jobs
    /// that were updated. A job whose row no longer exists is skipped together with its log rows.
    /// Returns the ids of the jobs it wrote, so the caller can tell which were skipped.
    /// <para>
    /// A job is written only while its row is still <c>Processing</c> and still held by the run in
    /// <paramref name="owners"/> (the entry at the same index; see <see cref="JobRunOwner"/>): a run whose job
    /// <c>StaleJobRecovery</c> took back, and another claim then took, is skipped like a deleted row, so it
    /// cannot finish the new run's row.
    /// </para>
    /// <para>
    /// A job whose row asks for cancellation is written only as <c>Completed</c> or <c>Deleted</c>, or as
    /// <c>Failed</c> when the row's <c>CancellationMode</c> is <see cref="CancellationMode.GracefulFail"/> (a
    /// cancel): any other completion of a job deleted or cancelled while it ran is skipped too, and the caller
    /// sends it again as the request asks.
    /// </para>
    /// <para>
    /// Each job appears at most once in <paramref name="jobs"/>: the result names jobs, and a log row goes with the
    /// job it names when that job was written. A caller holding two runs of one job sends the second in a later call.
    /// </para>
    /// <para>
    /// Through the change tracker the same flush is one UPDATE and one INSERT per row. Runs on the
    /// context's connection and joins its current transaction when there is one. Without one it is still
    /// atomic: the jobs and their log rows commit together or not at all (one statement on PostgreSQL; on
    /// SQL Server, whose form is two statements, the provider wraps them in a transaction of its own).
    /// </para>
    /// </summary>
    Task<IReadOnlyCollection<Guid>> CompleteJobsAsync(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct);

    /// <summary>
    /// Renews the keep-alive of a worker group's running jobs in one statement (rule 6.14): sets
    /// <c>LastKeepAlive</c> to <paramref name="now"/> and <c>CurrentWorkerId</c> to the run's worker on
    /// each job of <paramref name="runs"/> that is still <c>Processing</c> and still held by that run
    /// (<see cref="JobRunOwner"/>), and returns those whose <c>CancellationMode</c> asks for cancellation.
    /// Warp does not call it: the worker calls <see cref="RenewRunningJobsWithModeAsync"/>. Removed in 11.0.
    /// </summary>
#pragma warning disable S1133 // Removed in 11.0; kept until then so code that names it still compiles.
    [Obsolete("Warp no longer calls RenewRunningJobsAsync: implement and call RenewRunningJobsWithModeAsync. Removed in 11.0.")]
#pragma warning restore S1133
    Task<IReadOnlyCollection<Guid>> RenewRunningJobsAsync(
        DbContext context,
        IReadOnlyList<JobRunOwner> runs,
        DateTime now,
        CancellationToken ct);

    /// <summary>
    /// <see cref="RenewRunningJobsAsync"/>, returning with each job to cancel the <c>CancellationMode</c> its
    /// row carries, which says how the job ends once its handler has stopped: deleted, or failed without a
    /// retry. Still one statement; the worker calls <see cref="RenewRunningJobsAndReportAsync"/>.
    /// <para>
    /// The default implementation is for a provider written before this member existed: it calls
    /// <see cref="RenewRunningJobsAsync"/> and reports every cancellation as
    /// <see cref="CancellationMode.Graceful"/>, so on such a provider a cancelled job still stops but ends
    /// <c>Deleted</c>, as it did before the two were told apart. Implement it to return the stored mode.
    /// In 11.0 this default is removed and every provider must implement the member.
    /// </para>
    /// </summary>
    async Task<IReadOnlyCollection<RunningJobCancellation>> RenewRunningJobsWithModeAsync(
        DbContext context,
        IReadOnlyList<JobRunOwner> runs,
        DateTime now,
        CancellationToken ct)
    {
#pragma warning disable CS0618 // The fallback for a provider written before this member existed; both go in 11.0.
        var cancelled = await RenewRunningJobsAsync(context, runs, now, ct);
#pragma warning restore CS0618

        return [.. cancelled.Select(x => new RunningJobCancellation(x, CancellationMode.Graceful))];
    }

    /// <summary><see cref="RenewRunningJobsWithModeAsync"/>, also naming the jobs of <paramref name="runs"/> it did not renew because their row is no longer that run's; the form the worker calls, still one statement.</summary>
    async Task<RunningJobRenewal> RenewRunningJobsAndReportAsync(
        DbContext context,
        IReadOnlyList<JobRunOwner> runs,
        DateTime now,
        CancellationToken ct)
    {
        // A provider written before this member: it cannot tell which rows it left alone, so nothing is reported.
        var cancellations = await RenewRunningJobsWithModeAsync(context, runs, now, ct);

        return new RunningJobRenewal(cancellations, null);
    }

    /// <summary>
    /// Claims, in one statement, every task of <paramref name="names"/> that is due (or asked for by a
    /// signal) and whose lease is free: stamps this server, moves its next run to the next multiple of its
    /// interval at least half an interval away, and leases it until then. Returns every named task with whether this call claimed it and how long
    /// until it is next due, and whether a server other than <paramref name="serverId"/> has heartbeated within
    /// <paramref name="liveWindow"/>. Every time is the database's own (rule 6.23): a lease never depends on
    /// two servers' clocks agreeing.
    /// </summary>
    Task<ClusterTaskClaims> ClaimClusterTasksAsync(
        DbContext context,
        IReadOnlyList<string> names,
        Guid serverId,
        TimeSpan liveWindow,
        CancellationToken ct);

    /// <summary>
    /// A signal asked for <paramref name="name"/> to run now: claims it if its lease is free or already
    /// this server's (returns true; the caller runs it), otherwise marks a run request on the row, which
    /// the next claim honours. The caller asks only for a task it is not running, so a lease of its own is
    /// one an idle run left behind without a completion (rule 6.23): it must not keep the run waiting until
    /// the lease ends.
    /// </summary>
    Task<bool> RequestClusterTaskRunAsync(DbContext context, string name, Guid serverId, CancellationToken ct);

    /// <summary>Extends this server's lease on <paramref name="name"/> to at least one interval from now (never shortens it); false if it no longer holds it.</summary>
    Task<bool> RenewClusterTaskLeaseAsync(DbContext context, string name, Guid serverId, CancellationToken ct);

    /// <summary>
    /// Ends this server's run of a task: frees the lease; makes the task due at its next grid point when
    /// the run did work, or at once when <see cref="ClusterTaskCompletion.Rerun"/> is set or a run request
    /// arrived meanwhile; and records the run when <see cref="ClusterTaskCompletion.Record"/> is set.
    /// Returns whether the task is then due at once, so the caller knows to claim again; false also when
    /// this server no longer held the task. A completion that only frees the lease leaves the next run
    /// where the claim put it.
    /// </summary>
    Task<bool> CompleteClusterTaskAsync(DbContext context, ClusterTaskCompletion completion, CancellationToken ct);

    /// <summary>
    /// Creates the rows of the named tasks the cluster has not seen (due at once) and sets every named task's
    /// interval, in one statement that never fails on a row another server inserted first: servers starting
    /// together each register every task, and a lost insert must not surface as an error (rule 6.23).
    /// </summary>
    Task RegisterClusterTasksAsync(DbContext context, IReadOnlyList<ClusterTaskRegistration> tasks, CancellationToken ct);
}
