using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Notifications;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Notifications;

/// <summary>
/// NoDb coverage for <see cref="NotificationDispatch"/>: which tracked job rows become post-commit wake-ups
/// (one per queue for enqueued jobs, one for any enqueued messages, one naming the awaited parents), and
/// the local signal each notification fires.
/// </summary>
[Trait("Category", "NoDb")]
public sealed class NotificationDispatchTests
{
    [TimedFact]
    public void CapturePending_EnqueuedJobsInTwoQueuesOneRepeated_OneJobEnqueuedPerQueue()
    {
        using var ctx = NewContext();
        ctx.Set<Job>().AddRange(NewJob(JobKind.Job, State.Enqueued, "critical"), NewJob(JobKind.Job, State.Enqueued, "critical"), NewJob(JobKind.Job, State.Enqueued, "reports"));

        var notifications = NotificationDispatch.CapturePending(ctx);

        notifications.ShouldBe([new Notification(NotificationKind.JobEnqueued, "critical"), new Notification(NotificationKind.JobEnqueued, "reports")]);
    }

    [TimedFact]
    public void CapturePending_EnqueuedJobWithAnEmptyQueue_NamesTheDefaultQueue()
    {
        using var ctx = NewContext();
        ctx.Set<Job>().Add(NewJob(JobKind.Job, State.Enqueued, string.Empty));

        var notifications = NotificationDispatch.CapturePending(ctx);

        notifications.ShouldBe([new Notification(NotificationKind.JobEnqueued, "default")]);
    }

    [TimedFact]
    public void CapturePending_TwoEnqueuedMessages_OneMessageEnqueued()
    {
        using var ctx = NewContext();
        ctx.Set<Job>().AddRange(NewJob(JobKind.Message, State.Enqueued, "default"), NewJob(JobKind.Message, State.Enqueued, "default"));

        var notifications = NotificationDispatch.CapturePending(ctx);

        notifications.ShouldBe([new Notification(NotificationKind.MessageEnqueued, null)]);
    }

    [TimedFact]
    public void CapturePending_ScheduledJobAndMessage_EmitNothing()
    {
        // Scheduled rows announce themselves when the activation task flips them.
        using var ctx = NewContext();
        ctx.Set<Job>().AddRange(NewJob(JobKind.Job, State.Scheduled, "default"), NewJob(JobKind.Message, State.Scheduled, "default"));

        var notifications = NotificationDispatch.CapturePending(ctx);

        notifications.ShouldBeEmpty();
    }

    [TimedFact]
    public void CapturePending_UnchangedEnqueuedJobAndAwaitingChild_EmitNothing()
    {
        // Only rows this save adds announce anything.
        using var ctx = NewContext();
        var child = NewJob(JobKind.Job, State.Awaiting, "default");
        child.ParentJobId = Guid.NewGuid();
        ctx.Set<Job>().AttachRange(NewJob(JobKind.Job, State.Enqueued, "default"), child);

        var notifications = NotificationDispatch.CapturePending(ctx);

        notifications.ShouldBeEmpty();
    }

    [TimedFact]
    public void CapturePending_AwaitingChildrenOfTwoParents_OneJobFinalizedNamingBothParents()
    {
        using var ctx = NewContext();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        ctx.Set<Job>().AddRange(Awaiting(first), Awaiting(first), Awaiting(second));

        var notifications = NotificationDispatch.CapturePending(ctx);

        var notification = notifications.ShouldHaveSingleItem();
        notification.Kind.ShouldBe(NotificationKind.JobFinalized);
        notification.Queue.ShouldBe(FinalizedParentsPayload.Encode([], [first, second]));
    }

    [TimedFact]
    public void SignalLocally_MessageEnqueued_WakesMessageSubscribers()
    {
        var signals = new ServerTaskSignals<TestContext>();
        var woken = 0;
        using var subscription = signals.Subscribe(ServerTaskSignal.MessageEnqueued, () => Interlocked.Increment(ref woken));

        NotificationDispatch.SignalLocally([new Notification(NotificationKind.MessageEnqueued, null)], signals);

        woken.ShouldBe(1);
    }

    private static TestContext NewContext()
    {
        return new TestContext(
            new DbContextOptionsBuilder<TestContext>()
                .UseInMemoryDatabase($"warp-dispatch-{Guid.NewGuid():N}")
                .Options);
    }

    private static Job Awaiting(Guid parentId)
    {
        var job = NewJob(JobKind.Job, State.Awaiting, "default");
        job.ParentJobId = parentId;

        return job;
    }

    private static Job NewJob(JobKind kind, State state, string queue)
    {
        return new Job
        {
            Id = Guid.NewGuid(),
            Kind = kind,
            CurrentState = state,
            Queue = queue,
        };
    }
}
