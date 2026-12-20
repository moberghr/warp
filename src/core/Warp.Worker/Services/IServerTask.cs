using Warp.Core.Events;

namespace Warp.Worker.Services;

/// <summary>
/// Contract for a background server task. A task is a plain DI-registered unit of work;
/// <see cref="ServerTaskHost{TContext}"/> drives it: claims the task's lease (when
/// <see cref="ClusterWide"/>), opens a fresh scope per iteration, calls
/// <see cref="ExecuteAsync"/>, and records the run on the task's <c>ClusterTask</c> row and in
/// <c>ServerLog</c>.
/// </summary>
/// <remarks>
/// Implementers MUST call <c>SaveChangesAsync</c> before returning from
/// <see cref="ExecuteAsync"/>. The host opens a new scope for bookkeeping, so any tracker
/// state left behind inside the task's own scope is discarded — but the task still has to
/// commit its own work.
/// </remarks>
public interface IServerTask
{
    /// <summary>
    /// Display name shown on the dashboard and used as the <c>ServerTask</c> row key for
    /// this server.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Non-null for a cluster-wide task, which one server at a time runs under a lease;
    /// <c>null</c> if this task runs on every server independently (e.g. heartbeat).
    /// Only null or not null is read: no lock is taken, and the lease is keyed by <see cref="Name"/>, so two
    /// tasks with the same key do not exclude each other. Warp reads <see cref="ClusterWide"/>, whose default
    /// reads this. Removed in 11.0.
    /// </summary>
#pragma warning disable S1133 // Removed in 11.0; kept until then so code that names it still compiles.
    [Obsolete("LockKey's value is not read: override ClusterWide instead (false for a task every server runs). Until 11.0 removes LockKey, implement it as null or any string.")]
#pragma warning restore S1133
    string? LockKey { get; }

    /// <summary>
    /// <c>true</c> for a cluster-wide task, which one server at a time runs under a lease keyed by
    /// <see cref="Name"/>; <c>false</c> for a task every server runs for itself (e.g. heartbeat).
    /// The default is <c>true</c> when <see cref="LockKey"/> is set, so a task written before this member existed
    /// keeps its behaviour. Read once, when the server starts.
    /// </summary>
#pragma warning disable CS0618 // Until 11.0 the default follows the older member, so existing tasks keep their shape.
    bool ClusterWide => LockKey is not null;
#pragma warning restore CS0618

    /// <summary>
    /// Auto-run interval. Returning <c>null</c> disables the auto-run loop for this task;
    /// the host will not schedule it. The task stays resolvable via DI for manual triggers.
    /// </summary>
    TimeSpan? DefaultInterval { get; }

    /// <summary>
    /// Do the work. Return a non-null status message when work was performed (drives the
    /// re-run and log-on-success decisions in the host loop); return <c>null</c> when
    /// there was nothing to do. Must call <c>SaveChangesAsync</c> before returning.
    /// </summary>
    Task<string?> ExecuteAsync(CancellationToken ct);

    /// <summary>
    /// When <c>true</c> (default), the host re-runs the task immediately if the last call
    /// returned non-null. Override to <c>false</c> for tasks that should always wait for
    /// their configured interval. Read once, when the server starts: return a constant, and end a
    /// drain by returning <c>null</c> from <see cref="ExecuteAsync"/>.
    /// </summary>
    bool RerunImmediately => true;

    /// <summary>
    /// When <c>true</c> (default), the host writes a <c>ServerLog</c> row on each
    /// successful run that did work, i.e. returned a message (a run that returns <c>null</c> writes
    /// none). Override to <c>false</c> for high-frequency tasks like heartbeat.
    /// </summary>
    bool LogOnSuccess => true;

    /// <summary>
    /// Push-event channels that should wake this task's loop. Default: none (pure polling).
    /// The host subscribes the loop's <c>Signal</c> method to each declared channel on
    /// <see cref="ServerTaskSignals{TContext}"/> at startup and unsubscribes on shutdown.
    /// </summary>
    IEnumerable<ServerTaskSignal> Signals => [];

    /// <summary>
    /// When <c>true</c> (default), the host runs this task's iteration inside a transaction
    /// of its own, so everything a pass writes commits together. No lock is taken: the task's lease
    /// decides which server runs it.
    /// <para>
    /// Override to <c>false</c> only when <see cref="ExecuteAsync"/> needs to commit and
    /// release its work in multiple distinct transactions per iteration (so each commit's
    /// state is visible to other servers before the next), or when the task opens explicit
    /// transactions with <c>BeginTransactionAsync</c>. Both patterns are rare — built-in
    /// Warp server tasks all fit the single-transaction model.
    /// </para>
    /// <para>
    /// The task must be <see cref="ClusterWide"/> for this flag to take effect; a task every server runs for
    /// itself runs without a transaction of the host's.
    /// </para>
    /// </summary>
    bool LocksWithTransaction => true;

    /// <summary>
    /// Post-commit hook invoked by the host <b>after</b> the iteration's work has committed — after the
    /// host's transaction commits on the <see cref="LocksWithTransaction"/> path, or after
    /// <see cref="ExecuteAsync"/> returns otherwise. Not called when <see cref="ExecuteAsync"/> throws (the transaction rolled back).
    /// <para>
    /// The default is a no-op. Override it for work that must observe committed state — e.g. dispatching an
    /// operational notification for a change the iteration just made durable. <see cref="ExecuteAsync"/>
    /// runs inside that transaction, so it must <b>not</b> fire such side effects itself (they would be
    /// pre-commit and a rollback could undo the underlying change); buffer them in the task and act here.
    /// </para>
    /// </summary>
    Task OnCommittedAsync(CancellationToken ct) => Task.CompletedTask;
}
