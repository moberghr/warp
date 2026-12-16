using System.Threading.Channels;
using Warp.Core.Buffering;
using Warp.Core.Logging;

namespace Warp.Core.Notifications;

/// <summary>
/// In-process hand-off between <see cref="EnqueueNotificationInterceptor{TContext}"/> (which knows
/// jobs were committed) and the relays that tell other processes: <see cref="EnqueueNotificationRelay"/>,
/// and <see cref="FinalizedNotificationRelay"/> for <see cref="NotificationKind.JobFinalized"/>, which has a
/// queue of its own so finished jobs can neither delay nor crowd out an enqueue.
/// It has no dependencies, so the interceptor can be built at any point of startup — it never needs
/// the transport (#322).
/// <para>
/// Only active when <c>UseDatabasePush()</c> registered the relays; otherwise there is no one to tell
/// and <see cref="Announce"/> does nothing. Bounded and lossy like the other <see cref="DrainQueue{TItem}"/>
/// pipelines: a full queue drops the notification and counts it on <c>warp.notifications.dropped</c>,
/// which costs at most one poll interval — the listener also drains on every reconnect.
/// </para>
/// </summary>
internal sealed class EnqueueAnnouncements
{
    internal const int Capacity = 10_000;

    private readonly DrainQueue<Notification> _queue = new(Capacity);
    private readonly DrainQueue<Notification> _finalizedQueue = new(Capacity);
    private readonly bool _hasRelay;
    private volatile bool _finalizedCompleted;

    public EnqueueAnnouncements(IEnumerable<EnqueueNotificationRelayMarker> relays)
    {
        _hasRelay = relays.Any();
    }

    /// <summary>
    /// Whether finished jobs can be announced here: their relay is registered, and not stopped with its host.
    /// A worker whose handler outlived the host publishes its notification itself (#446).
    /// </summary>
    public bool IsActive => _hasRelay && !_finalizedCompleted;

    public ChannelReader<Notification> Reader => _queue.Reader;

    public ChannelReader<Notification> FinalizedReader => _finalizedQueue.Reader;

    public void Announce(IReadOnlyList<Notification> committed)
    {
        if (!_hasRelay)
        {
            return;
        }

        for (var i = 0; i < committed.Count; i++)
        {
            var queue = committed[i].Kind == NotificationKind.JobFinalized ? _finalizedQueue : _queue;
            if (!queue.TryAdd(committed[i]))
            {
                WarpTelemetry.NotificationsDropped.Add(1);
            }
        }
    }

    public void Complete() => _queue.Complete();

    public void CompleteFinalized()
    {
        _finalizedCompleted = true;
        _finalizedQueue.Complete();
    }
}
