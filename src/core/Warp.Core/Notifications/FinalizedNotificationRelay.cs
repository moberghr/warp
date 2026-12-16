using System.Threading.Channels;
using Warp.Core.Buffering;

namespace Warp.Core.Notifications;

/// <summary>
/// Publishes the cross-process <c>JobFinalized</c> notifications, at most one flush per
/// <see cref="MinSpacing"/>. In single-worker mode every finished job announces one, and the receiver only
/// uses them to wake its Orchestrator (with the ids to look at) and its dashboard, so many in a short time
/// mean no more than one that names them all. Published back to back they buried the listeners, and the
/// next enqueue wake waited behind them.
/// <para>
/// The first announcement after a quiet spell goes out at once. One that comes sooner than
/// <see cref="MinSpacing"/> after the last publish stays in the queue until then and goes out with
/// everything announced meanwhile, so a job that finished after the last publish always causes another.
/// Enqueue notifications have their own relay (<see cref="EnqueueNotificationRelay"/>) and never wait here.
/// </para>
/// <para>
/// The spacing bounds flushes, not notifications. A flush is one notification unless its ids do not fit one
/// payload (<see cref="FinalizedParentsPayload.MaxIds"/>); the rest are sent with it, not held back, since a
/// receiver waits for them. Only a full queue skips the wait: it drains at once rather than drop announcements.
/// The sends are not spaced themselves: the receiver folds the wakes anyway.
/// </para>
/// </summary>
internal sealed class FinalizedNotificationRelay : DrainService<Notification>
{
    // Well inside the least time between two passes of a woken Orchestrator (ServerTaskSignalInterval, 500 ms by
    // default), which folds the wakes that arrive closer together anyway.
    internal static readonly TimeSpan MinSpacing = TimeSpan.FromMilliseconds(100);

    private readonly EnqueueAnnouncements _announcements;
    private readonly IWarpNotificationTransport _transport;
    private long? _lastPublishAt;

    public FinalizedNotificationRelay(EnqueueAnnouncements announcements, IWarpNotificationTransport transport)
    {
        _announcements = announcements;
        _transport = transport;
    }

    /// <summary>
    /// The clock the spacing runs on, for tests. Not the registered <see cref="TimeProvider"/>: an application
    /// that freezes its clock must not hold back notifications.
    /// </summary>
    internal TimeProvider SpacingClock { get; init; } = TimeProvider.System;

    protected override ChannelReader<Notification> Reader => _announcements.FinalizedReader;

    // Everything the queue can hold: what waited out the spacing goes in one flush, not the rest a spacing later, and
    // only a full queue skips the wait.
    protected override int BatchSize => EnqueueAnnouncements.Capacity;

    protected override TimeSpan ShutdownDrainBudget => TimeSpan.FromSeconds(5);

    // What is left of the spacing since the last publish: nothing for the first one after a quiet spell.
    protected override TimeSpan BatchWindow =>
        _lastPublishAt is { } last ? MinSpacing - SpacingClock.GetElapsedTime(last) : TimeSpan.Zero;

    protected override TimeProvider Clock => SpacingClock;

    protected override void CompleteWriting() => _announcements.CompleteFinalized();

    // FireAsync never throws (transports log and count failures), which DrainService requires of a flush.
    // The payloads name the finished jobs and their parents, so they are merged, not folded: one notification
    // per batch, more only past the payload's id limit.
    protected override Task FlushAsync(List<Notification> batch, CancellationToken cancellationToken)
    {
        _lastPublishAt = SpacingClock.GetTimestamp();
        var notifications = FinalizedParentsPayload.Merge(batch.Select(x => x.Queue))
            .ConvertAll(x => new Notification(NotificationKind.JobFinalized, x));

        return NotificationDispatch.FireAsync(_transport, notifications, cancellationToken);
    }
}
