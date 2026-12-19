using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Notifications;
using Warp.Core.Services;

namespace Warp.Worker.Services;

/// <summary>
/// Flips jobs in <see cref="State.Scheduled"/> to <see cref="State.Enqueued"/> when their
/// <c>ScheduleTime</c> has elapsed. Time-driven, always polling — there is no event trigger
/// for "schedule time elapsed", so this task never participates in DB-push wake-up.
/// <para>
/// It does announce its own activations, though: a flipped row is an enqueue site like any other
/// (§6.3/§2.9), and <c>NotificationDispatch.CapturePending</c> cannot see it — that walks the change
/// tracker for <b>Added</b> <see cref="Job"/> rows and an activation is Modified — so the wake is built
/// from the flip itself. Under the server-task host that wake is buffered and fired from
/// <see cref="OnCommittedAsync"/> (§8.25): <see cref="ExecuteAsync"/> runs inside the host's lock
/// transaction, so a dispatch there sends workers querying for rows that are not committed yet.
/// </para>
/// <para>
/// A pass flips at most <see cref="WarpServerConfiguration.ServerTaskBatchSize"/> rows, the oldest
/// <c>ScheduleTime</c> first (§2.8), so a backlog that fell due together (a retry storm, a server that was
/// down, many jobs scheduled for one instant) is a run of short transactions, each announced from its own
/// <see cref="OnCommittedAsync"/>, instead of one transaction over every row. A pass that activated anything
/// returns a message, so the host reruns it at once (<see cref="IServerTask.RerunImmediately"/>) until a pass
/// finds nothing due.
/// </para>
/// </summary>
internal sealed class ScheduledJobActivation<TContext> : IServerTask
    where TContext : DbContext
{
    private readonly DbContext _context;
    private readonly TimeProvider _time;
    private readonly IWarpNotificationTransport _transport;
    private readonly WarpServerConfiguration _configuration;
    private readonly IWarpSqlQueries<TContext> _sqlQueries;
    private readonly ServerTaskSignals<TContext> _signals;
    private readonly List<Notification> _pendingNotifications = [];

    public ScheduledJobActivation(
        IWarpServerContext serverContext,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider time,
        IWarpNotificationTransport transport,
        IOptions<WarpServerConfiguration> configuration,
        IWarpSqlQueries<TContext> sqlQueries,
        ServerTaskSignals<TContext> signals)
    {
        _context = serverContext.Context;
        _time = time;
        _transport = transport;
        _configuration = configuration.Value;
        _sqlQueries = sqlQueries;
        _signals = signals;
    }

    public string Name => "ScheduledJobActivation";

    public string? LockKey => "warp:scheduled-activation";

    public TimeSpan? DefaultInterval => _configuration.ScheduledActivationInterval;

    public async Task<string?> ExecuteAsync(CancellationToken ct)
    {
        var result = await ActivateWithNotifyAsync(ct);

        return result.Activated > 0 ? $"Activated {result.Activated} scheduled jobs" : null;
    }

    // Post-commit hook (§8.25): the task host calls this only after its lock transaction has committed —
    // and never on a throw/rollback, which leaves the buffer to die with this scoped instance.
    public async Task OnCommittedAsync(CancellationToken ct)
    {
        if (_pendingNotifications.Count == 0)
        {
            return;
        }

        var notifications = _pendingNotifications.ToList();
        _pendingNotifications.Clear();

        // CancellationToken.None: a shutdown mid-iteration still leaves the activations committed, and
        // workers should hear about them rather than wait out their own backoff.
        await NotificationDispatch.DispatchAsync(notifications, _signals, _transport, CancellationToken.None);
    }

    internal async Task<(int Activated, List<string> Queues)> ActivateWithNotifyAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        // One round-trip: atomically flip the oldest due Scheduled rows, at most ServerTaskBatchSize of
        // them, to Enqueued AND stream back (Id, Queue, ScheduleTime) per activated row. The cap keeps the
        // pass's transaction, its tracked JobLog rows and its row locks bounded (§2.8); do not remove it
        // to "activate faster" — the rerun drains the rest at once.
        var activated = await _sqlQueries.ActivateScheduledJobsAsync(_context, now, _configuration.ServerTaskBatchSize, ct);

        if (activated.Count == 0)
        {
            return (0, []);
        }

        // Per-row JobLog "Enqueued" entry — atomic with the UPDATE via the xact-lock
        // transaction that wraps ExecuteAsync (LocksWithTransaction defaults to true on
        // IServerTask; ServerTaskRunner opens one transaction around ExecuteAsync and
        // commits both this SaveChanges and the UPDATE
        // above together). If this insert fails the outer commit also fails — operators
        // never see "state=Enqueued with no log row" in the dashboard.
        foreach (var entry in activated)
        {
            _context.Set<JobLog>().Add(new JobLog
            {
                JobId = entry.Id,
                EventType = JobLogEventTypes.Enqueued,
                Timestamp = now,
                Level = "Information",
                Message = "Enqueued from Scheduled — was scheduled at "
                    + entry.ScheduleTime.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            });
        }

        await _context.SaveChangesAsync(ct);

        var distinctQueues = activated
            .Select(a => a.Queue)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var notifications = distinctQueues.ConvertAll(q => new Notification(NotificationKind.JobEnqueued, q));

        // Under the task host there is an ambient lock transaction, so nothing above is durable yet and the
        // wake has to wait for OnCommittedAsync. A direct caller (test, admin trigger) has no ambient
        // transaction — the UPDATE and the SaveChanges each committed on their own — so it can fire now,
        // and would otherwise never see the wake at all since nothing calls the hook for it.
        if (_context.Database.CurrentTransaction != null)
        {
            _pendingNotifications.AddRange(notifications);
        }
        else
        {
            await NotificationDispatch.DispatchAsync(notifications, _signals, _transport, ct);
        }

        return (activated.Count, distinctQueues);
    }
}
