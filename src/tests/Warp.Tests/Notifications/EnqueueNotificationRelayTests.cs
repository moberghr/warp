using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Shouldly;
using Warp.Core.Enums;
using Warp.Core.Notifications;
using Warp.Tests.Helpers;

namespace Warp.Tests.Notifications;

// The relay publishes what the enqueue interceptor announced (#322). It folds whatever queued up
// into one notification per (kind, queue), and publishes what is still queued when the host stops.
// Finished jobs go through a relay of their own, which leaves a least time between two publishes.
[Trait("Category", "NoDb")]
public class EnqueueNotificationRelayTests
{
    [TimedFact]
    public async Task Relay_QueuedAnnouncements_PublishesOnePerKindAndQueue()
    {
        var announcements = new EnqueueAnnouncements([new EnqueueNotificationRelayMarker()]);
        using var transport = new RecordingTransport();
        using var relay = new EnqueueNotificationRelay(announcements, transport);

        // Queued before the relay starts, so its first read finds all of them at once.
        announcements.Announce(
        [
            new Notification(NotificationKind.JobEnqueued, "a"),
            new Notification(NotificationKind.JobEnqueued, "a"),
            new Notification(NotificationKind.JobEnqueued, "b"),
            new Notification(NotificationKind.MessageEnqueued, null),
            new Notification(NotificationKind.MessageEnqueued, null),
        ]);

        await relay.StartAsync(Xunit.TestContext.Current.CancellationToken);
        await transport.WaitForCount(3);
        await relay.StopAsync(Xunit.TestContext.Current.CancellationToken);

        transport.Published.Count.ShouldBe(3);
        transport.Published.ShouldContain((NotificationKind.JobEnqueued, (string?)"a"));
        transport.Published.ShouldContain((NotificationKind.JobEnqueued, (string?)"b"));
        transport.Published.ShouldContain((NotificationKind.MessageEnqueued, (string?)null));
    }

    [TimedFact]
    public async Task FinalizedRelay_JobsQueuedTogether_PublishesOneNotificationNamingEveryJob()
    {
        // Single-worker mode announces one per finished job; publishing each was a round trip per job.
        var announcements = new EnqueueAnnouncements([new EnqueueNotificationRelayMarker()]);
        using var transport = new RecordingTransport();
        using var relay = new FinalizedNotificationRelay(announcements, transport);
        var jobs = Enumerable.Range(0, 3).Select(_ => (Parent: Guid.NewGuid(), Job: Guid.NewGuid())).ToList();
        announcements.Announce([.. jobs.Select(x => Finalized(x.Parent, x.Job))]);

        await relay.StartAsync(Xunit.TestContext.Current.CancellationToken);
        await transport.WaitForCount(1);
        await relay.StopAsync(Xunit.TestContext.Current.CancellationToken);

        var finalized = transport.Published.ShouldHaveSingleItem();
        finalized.Kind.ShouldBe(NotificationKind.JobFinalized);
        foreach (var (parent, job) in jobs)
        {
            finalized.Queue.ShouldNotBeNull().ShouldContain(parent.ToString("N"));
            finalized.Queue.ShouldContain(job.ToString("N"));
        }
    }

    [TimedFact]
    public async Task FinalizedRelay_JobsFinishingOneAfterAnother_PublishesTheFirstAtOnceAndTheRestTogether()
    {
        // The relay keeps up with every announcement here, so without the spacing each would be published alone.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var clock = new SignallingTimeProvider();
        var announcements = new EnqueueAnnouncements([new EnqueueNotificationRelayMarker()]);
        using var transport = new RecordingTransport();
        using var relay = new FinalizedNotificationRelay(announcements, transport) { SpacingClock = clock };
        await relay.StartAsync(ct);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();

        // Nothing was published yet: no wait, the clock stands still.
        announcements.Announce([Finalized(Guid.NewGuid(), first)]);
        await transport.WaitForCount(1);

        announcements.Announce([Finalized(Guid.NewGuid(), second)]);
        await clock.TimerCreated.Task.WaitAsync(ct);
        announcements.Announce([Finalized(Guid.NewGuid(), third)]);
        transport.Published.Count.ShouldBe(1);

        // No announcement follows: the jobs that finished after the last publish cause the next one themselves.
        clock.Advance(FinalizedNotificationRelay.MinSpacing);
        await transport.WaitForCount(2);
        await relay.StopAsync(ct);

        transport.Published.Count.ShouldBe(2);
        transport.Published[0].Queue.ShouldNotBeNull().ShouldContain(first.ToString("N"));
        transport.Published[1].Queue.ShouldNotBeNull().ShouldContain(second.ToString("N"));
        transport.Published[1].Queue.ShouldNotBeNull().ShouldContain(third.ToString("N"));
    }

    [TimedFact]
    public async Task FinalizedRelay_MoreThanAThousandWaitingForTheSpacing_PublishesThemAllAtItsEnd()
    {
        // With a smaller batch the jobs past it waited for a second spacing, and a thousand queued skipped the first.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var clock = new SignallingTimeProvider();
        var announcements = new EnqueueAnnouncements([new EnqueueNotificationRelayMarker()]);
        using var transport = new RecordingTransport();
        using var relay = new FinalizedNotificationRelay(announcements, transport) { SpacingClock = clock };
        await relay.StartAsync(ct);
        announcements.Announce([Finalized(Guid.NewGuid(), Guid.NewGuid())]);
        await transport.WaitForCount(1);
        var parent = Guid.NewGuid();
        List<Notification> waiting = [.. Enumerable.Range(0, 1_001).Select(_ => Finalized(parent, Guid.NewGuid()))];

        announcements.Announce(waiting);
        await clock.TimerCreated.Task.WaitAsync(ct);
        transport.Published.Count.ShouldBe(1);
        clock.Advance(FinalizedNotificationRelay.MinSpacing);

        // As one flush merges them; the payload's id limit splits them into several notifications.
        var expected = FinalizedParentsPayload.Merge(waiting.Select(x => x.Queue)).Count;
        await transport.WaitForCount(1 + expected);
        var published = string.Join('|', transport.Published.Skip(1).Select(x => x.Queue));
        waiting
            .Select(x => x.Queue!.Split(';')[1])
            .Where(x => !published.Contains(x, StringComparison.Ordinal))
            .ShouldBeEmpty("jobs left for a later spacing");
    }

    [TimedFact]
    public async Task FinalizedRelay_JobFinishingAfterAQuietSpell_IsPublishedAtOnce()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var clock = new SignallingTimeProvider();
        var announcements = new EnqueueAnnouncements([new EnqueueNotificationRelayMarker()]);
        using var transport = new RecordingTransport();
        using var relay = new FinalizedNotificationRelay(announcements, transport) { SpacingClock = clock };
        await relay.StartAsync(ct);
        announcements.Announce([Finalized(Guid.NewGuid(), Guid.NewGuid())]);
        await transport.WaitForCount(1);
        clock.Advance(FinalizedNotificationRelay.MinSpacing);

        announcements.Announce([Finalized(Guid.NewGuid(), Guid.NewGuid())]);

        await transport.WaitForCount(2);
        clock.TimerCreated.Task.IsCompleted.ShouldBeFalse();
        await relay.StopAsync(ct);
    }

    [TimedFact]
    public async Task FinalizedRelay_StoppedDuringTheSpacing_PublishesWhatWaits()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var clock = new SignallingTimeProvider();
        var announcements = new EnqueueAnnouncements([new EnqueueNotificationRelayMarker()]);
        using var transport = new RecordingTransport();
        using var relay = new FinalizedNotificationRelay(announcements, transport) { SpacingClock = clock };
        await relay.StartAsync(ct);
        announcements.Announce([Finalized(Guid.NewGuid(), Guid.NewGuid())]);
        await transport.WaitForCount(1);
        var waiting = Guid.NewGuid();
        announcements.Announce([Finalized(Guid.NewGuid(), waiting)]);
        await clock.TimerCreated.Task.WaitAsync(ct);

        await relay.StopAsync(ct);

        transport.Published.Count.ShouldBe(2);
        transport.Published[1].Queue.ShouldNotBeNull().ShouldContain(waiting.ToString("N"));
        announcements.IsActive.ShouldBeFalse();
    }

    [TimedFact]
    public async Task FinalizedRelay_StoppedWhilePublishing_PublishesThatAndWhatIsStillQueued()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var announcements = new EnqueueAnnouncements([new EnqueueNotificationRelayMarker()]);
        using var transport = new RecordingTransport();
        using var relay = new FinalizedNotificationRelay(announcements, transport);
        var publishing = Guid.NewGuid();
        var queued = Guid.NewGuid();
        transport.HoldNextPublish();
        await relay.StartAsync(ct);
        announcements.Announce([Finalized(Guid.NewGuid(), publishing)]);
        await transport.WaitForPublishStarted();
        announcements.Announce([Finalized(Guid.NewGuid(), queued)]);

        var stopping = relay.StopAsync(ct);
        transport.ReleaseHeldPublish();
        await stopping;

        transport.Published.Count.ShouldBe(2);
        transport.Published[0].Queue.ShouldNotBeNull().ShouldContain(publishing.ToString("N"));
        transport.Published[1].Queue.ShouldNotBeNull().ShouldContain(queued.ToString("N"));
    }

    [TimedFact]
    public async Task Relays_FinishedJobsWaitForTheirSpacing_EnqueueIsPublishedAtOnce()
    {
        // The clock never moves again, so an enqueue that shared the wait of the finished job would never go out.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var clock = new SignallingTimeProvider();
        var announcements = new EnqueueAnnouncements([new EnqueueNotificationRelayMarker()]);
        using var transport = new RecordingTransport();
        using var enqueueRelay = new EnqueueNotificationRelay(announcements, transport);
        using var finalizedRelay = new FinalizedNotificationRelay(announcements, transport) { SpacingClock = clock };
        await enqueueRelay.StartAsync(ct);
        await finalizedRelay.StartAsync(ct);
        announcements.Announce([Finalized(Guid.NewGuid(), Guid.NewGuid())]);
        await transport.WaitForCount(1);
        announcements.Announce([Finalized(Guid.NewGuid(), Guid.NewGuid())]);
        await clock.TimerCreated.Task.WaitAsync(ct);

        announcements.Announce([new Notification(NotificationKind.JobEnqueued, "a"), new Notification(NotificationKind.MessageEnqueued, null)]);

        await transport.WaitForCount(3);
        transport.Published.Skip(1).ShouldBe([(NotificationKind.JobEnqueued, "a"), (NotificationKind.MessageEnqueued, null)]);
        await finalizedRelay.StopAsync(ct);
        await enqueueRelay.StopAsync(ct);
    }

    [TimedFact]
    public async Task Relay_StoppedWhilePublishing_PublishesWhatIsStillQueued()
    {
        var announcements = new EnqueueAnnouncements([new EnqueueNotificationRelayMarker()]);
        using var transport = new RecordingTransport();
        using var relay = new EnqueueNotificationRelay(announcements, transport);
        var ct = Xunit.TestContext.Current.CancellationToken;

        // Hold the relay inside its first publish, queue a second announcement behind it, and stop
        // the host while the first is still in flight: the second must still go out.
        transport.HoldNextPublish();
        await relay.StartAsync(ct);
        announcements.Announce([new Notification(NotificationKind.JobEnqueued, "first")]);
        await transport.WaitForPublishStarted();
        announcements.Announce([new Notification(NotificationKind.JobEnqueued, "queued")]);

        var stopping = relay.StopAsync(ct);
        transport.ReleaseHeldPublish();
        await stopping;

        transport.Published.ShouldBe([(NotificationKind.JobEnqueued, "first"), (NotificationKind.JobEnqueued, "queued")]);
    }

    [TimedFact]
    public void Announce_QueueFull_CountsTheDropsAndKeepsTheRest()
    {
        var announcements = new EnqueueAnnouncements([new EnqueueNotificationRelayMarker()]);
        long dropped = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, x) =>
        {
            if (string.Equals(instrument.Name, "warp.notifications.dropped", StringComparison.Ordinal))
            {
                x.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref dropped, value));
        listener.Start();

        // Nothing drains the queue here, so everything past its capacity is refused.
        var batch = Enumerable.Range(0, EnqueueAnnouncements.Capacity + 3)
            .Select(x => new Notification(NotificationKind.JobEnqueued, "q"))
            .ToList();
        announcements.Announce(batch);

        Interlocked.Read(ref dropped).ShouldBe(3);
        var kept = 0;
        while (announcements.Reader.TryRead(out _))
        {
            kept++;
        }

        kept.ShouldBe(EnqueueAnnouncements.Capacity);
    }

    [TimedFact]
    public void Announce_WithoutRelay_KeepsNothing()
    {
        var announcements = new EnqueueAnnouncements([]);

        announcements.Announce([new Notification(NotificationKind.JobEnqueued, "a")]);

        announcements.IsActive.ShouldBeFalse();
        announcements.Reader.TryRead(out _).ShouldBeFalse();
    }

    private static Notification Finalized(Guid parent, Guid job) =>
        new(NotificationKind.JobFinalized, FinalizedParentsPayload.Encode(parent, job));

    private sealed class RecordingTransport : IWarpNotificationTransport, IDisposable
    {
        private readonly ConcurrentQueue<(NotificationKind Kind, string? Queue)> _published = new();
        private readonly SemaphoreSlim _publishedSignal = new(0);
        private readonly SemaphoreSlim _publishStarted = new(0);
        private readonly SemaphoreSlim _release = new(0);
        private int _holdNext;

        public IReadOnlyList<(NotificationKind Kind, string? Queue)> Published => [.. _published];

        public Task ListenerReady { get; } = Task.CompletedTask;

        public async Task WaitForCount(int expected)
        {
            while (_published.Count < expected)
            {
                (await _publishedSignal.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken))
                    .ShouldBeTrue($"expected {expected} publishes, saw {_published.Count}");
            }
        }

        public void HoldNextPublish() => Interlocked.Exchange(ref _holdNext, 1);

        public void ReleaseHeldPublish() => _release.Release();

        public async Task WaitForPublishStarted() =>
            (await _publishStarted.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken))
                .ShouldBeTrue("the relay never started publishing");

        public async Task PublishAsync(NotificationKind kind, string? queue, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _holdNext, 0) == 1)
            {
                _publishStarted.Release();
                (await _release.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)).ShouldBeTrue("the held publish was never released");
            }

            // As a real transport does: a publish whose token is cancelled is not sent.
            ct.ThrowIfCancellationRequested();
            _published.Enqueue((kind, queue));
            _publishedSignal.Release();
        }

        public async IAsyncEnumerable<Notification> ListenAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield break;
        }

        public void Dispose()
        {
            _publishedSignal.Dispose();
            _publishStarted.Dispose();
            _release.Dispose();
        }
    }
}
