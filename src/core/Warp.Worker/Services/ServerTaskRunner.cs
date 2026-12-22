using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Warp.Core;
using Warp.Core.Events;

namespace Warp.Worker.Services;

/// <summary>What the scheduler needs to know about a server task, read once from its registration.</summary>
internal sealed record ServerTaskInfo(
    Type TaskType,
    string Name,
    bool ClusterWide,
    bool LocksWithTransaction,
    TimeSpan Interval,
    bool RerunImmediately,
    bool LogOnSuccess,
    IReadOnlyList<ServerTaskSignal> Signals,
    bool SkipsTimerSlot = false)
{
    /// <summary>A task every server runs for itself (the heartbeat): not cluster-wide, so no lease.</summary>
    public bool IsLocal => !ClusterWide;

    public static ServerTaskInfo From(IServerTask task) =>
        new(
            task.GetType(),
            task.Name,
            task.ClusterWide,
            task.LocksWithTransaction,
            task.DefaultInterval ?? TimeSpan.Zero,
            task.RerunImmediately,
            task.LogOnSuccess,
            [.. task.Signals],
            SkipsTimerSlot: IsRecurringJobScheduler(task.GetType()));

    // The recurring scheduler alone never waits for a timer slot (rule 6.23): an occurrence it finds
    // past the on-time window is skipped, not run late, so a pass held behind two long timer tasks
    // would lose runs on a healthy server. Its pass is short, so the connection cap barely moves.
    private static bool IsRecurringJobScheduler(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(RecurringJobScheduler<>);
}

/// <summary>
/// Runs one server task once, in its own scope, with the commit boundary the task declares. The one
/// place that knows how a task is executed: the scheduler calls it for a claimed task, and tests call it
/// through <c>ServerTaskHost.RunOnceAsync</c>.
/// <list type="bullet">
/// <item>A task that <see cref="IServerTask.LocksWithTransaction"/> runs inside one transaction, and
/// <see cref="IServerTask.OnCommittedAsync"/> runs after the commit.</item>
/// <item>A task that manages its own transactions (the message router) or is not cluster-wide (the heartbeat)
/// is just executed, and the hook runs after it.</item>
/// </list>
/// Which server may run a task is not decided here: the lease is (rule 6.23).
/// </summary>
internal sealed class ServerTaskRunner<TContext>
    where TContext : DbContext
{
    private readonly IServiceScopeFactory _scopes;

    public ServerTaskRunner(IServiceScopeFactory scopes) => _scopes = scopes;

    /// <summary>
    /// Runs the task once and returns its message. <paramref name="scheduledRun"/> tells a task that cares
    /// (<see cref="IScheduledRunAware"/>) that its schedule, not a signal, started the run. Exceptions from the
    /// task propagate, and the hook is then not called.
    /// </summary>
    public async Task<string?> RunAsync(ServerTaskInfo info, CancellationToken ct, bool scheduledRun = false) =>
        (await RunForOutcomeAsync(info, ct, scheduledRun)).Message;

    /// <summary>
    /// Runs the task once, as <see cref="RunAsync"/>, and also says whether more is known to wait
    /// (<see cref="IReportsBacklog"/>; true for a task that does not say, so it reruns after work as before).
    /// </summary>
    public async Task<ServerTaskOutcome> RunForOutcomeAsync(ServerTaskInfo info, CancellationToken ct, bool scheduledRun = false)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var task = scope.ServiceProvider
            .GetServices<IServerTask>()
            .First(x => x.GetType() == info.TaskType);
        if (task is IScheduledRunAware aware)
        {
            aware.BeginRun(scheduledRun);
        }

        if (info.IsLocal || !info.LocksWithTransaction)
        {
            var message = await task.ExecuteAsync(ct);
            await task.OnCommittedAsync(ct);

            return new ServerTaskOutcome(message, BacklogRemains(task));
        }

        // One transaction: every statement of a pass commits together.
        var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        string? result;
        await using (var transaction = await context.Database.BeginTransactionAsync(ct))
        {
            result = await task.ExecuteAsync(ct);
            await transaction.CommitAsync(ct);
        }

        await task.OnCommittedAsync(ct);

        return new ServerTaskOutcome(result, BacklogRemains(task));
    }

    private static bool BacklogRemains(IServerTask task) => task is not IReportsBacklog backlog || backlog.BacklogRemains;
}

/// <summary>What one run of a server task returned: its message, and whether more is known to wait.</summary>
internal sealed record ServerTaskOutcome(string? Message, bool BacklogRemains);
