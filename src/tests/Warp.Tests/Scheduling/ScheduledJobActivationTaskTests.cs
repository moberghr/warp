using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Notifications;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker.Services;

namespace Warp.Tests.Scheduling;

[GenerateDatabaseTests]
public abstract class ScheduledJobActivationTaskTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected ScheduledJobActivationTaskTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task Activate_WhenScheduleTimeElapsed_FlipsToEnqueued()
    {
        var ctx = _fixture.CreateContext();
        var now = DateTime.UtcNow;
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Scheduled,
            Queue = "default",
            Type = "TestType",
            Message = "{}",
            CreateTime = now.AddMinutes(-5),
            ScheduleTime = now.AddMinutes(-1),
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var actCtx = _fixture.CreateContext();
        var activated = (await Warp.Tests.Helpers.TestTasks.CreateScheduledJobActivation(actCtx, TimeProvider.System).ActivateWithNotifyAsync(CancellationToken.None)).Activated;

        activated.ShouldBe(1);
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FindAsync([jobId], Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        job.CurrentState.ShouldBe(State.Enqueued);
    }

    // A continuation scheduled for later reaches Scheduled through the Orchestrator once its parent completed, and
    // is activated like any other scheduled job when its time comes.
    [TimedFact]
    public async Task Activate_DueContinuationOfACompletedParent_FlipsToEnqueued()
    {
        var ctx = _fixture.CreateContext();
        var now = DateTime.UtcNow;
        var parentId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = parentId,
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            Queue = "default",
            Type = "TestType",
            Message = "{}",
            CreateTime = now.AddMinutes(-10),
            ScheduleTime = now.AddMinutes(-10),
        });
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Scheduled,
            Queue = "default",
            Type = "TestType",
            Message = "{}",
            CreateTime = now.AddMinutes(-10),
            ScheduleTime = now.AddMinutes(-1),
            ParentJobId = parentId,
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var actCtx = _fixture.CreateContext();
        var activated = (await Warp.Tests.Helpers.TestTasks.CreateScheduledJobActivation(actCtx, TimeProvider.System).ActivateWithNotifyAsync(CancellationToken.None)).Activated;

        activated.ShouldBe(1);
        var job = await _fixture.CreateContext().Set<Job>().FindAsync([jobId], Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        job.CurrentState.ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task Activate_WhenScheduleTimeInFuture_LeavesAlone()
    {
        var ctx = _fixture.CreateContext();
        var now = DateTime.UtcNow;
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Scheduled,
            Queue = "default",
            Type = "TestType",
            Message = "{}",
            CreateTime = now,
            ScheduleTime = now.AddMinutes(10),
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var actCtx = _fixture.CreateContext();
        var activated = (await Warp.Tests.Helpers.TestTasks.CreateScheduledJobActivation(actCtx, TimeProvider.System).ActivateWithNotifyAsync(CancellationToken.None)).Activated;

        activated.ShouldBe(0);
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FindAsync([jobId], Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        job.CurrentState.ShouldBe(State.Scheduled);
    }

    [TimedFact]
    public async Task Activate_DoesNotTouchEnqueuedRows()
    {
        var ctx = _fixture.CreateContext();
        var now = DateTime.UtcNow;
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Enqueued,
            Queue = "default",
            Type = "TestType",
            Message = "{}",
            CreateTime = now,
            ScheduleTime = now.AddMinutes(-1),
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var actCtx = _fixture.CreateContext();
        var activated = (await Warp.Tests.Helpers.TestTasks.CreateScheduledJobActivation(actCtx, TimeProvider.System).ActivateWithNotifyAsync(CancellationToken.None)).Activated;

        activated.ShouldBe(0);
    }

    [TimedFact]
    public async Task Activate_MultipleDueRows_ActivatesAll()
    {
        var ctx = _fixture.CreateContext();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 5; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Scheduled,
                Queue = i % 2 == 0 ? "default" : "critical",
                Type = "TestType",
                Message = "{}",
                CreateTime = now.AddMinutes(-5),
                ScheduleTime = now.AddMinutes(-1),
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var actCtx = _fixture.CreateContext();
        var activated = (await Warp.Tests.Helpers.TestTasks.CreateScheduledJobActivation(actCtx, TimeProvider.System).ActivateWithNotifyAsync(CancellationToken.None)).Activated;

        activated.ShouldBe(5);
        var readCtx = _fixture.CreateContext();
        var remaining = await readCtx.Set<Job>()
            .CountAsync(x => x.CurrentState == State.Scheduled, Xunit.TestContext.Current.CancellationToken);
        remaining.ShouldBe(0);
    }

    [TimedFact]
    public async Task ActivateWithNotify_WritesActivatedJobLog_PerActivatedRow_WithPreviousScheduleTime()
    {
        // Each Scheduled→Enqueued flip writes one JobLog row with EventType="Enqueued" and
        // the row's previous ScheduleTime in the message. Atomic with the state change via
        // the xact-lock transaction that wraps ExecuteAsync — so observers reading via the
        // ServerTaskLoop's lock release point see state=Enqueued AND the audit row together.
        var ctx = _fixture.CreateContext();
        var now = DateTime.UtcNow;
        var scheduledAt = now.AddMinutes(-1);
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Scheduled,
            Queue = "default",
            Type = "TestType",
            Message = "{}",
            CreateTime = now.AddMinutes(-5),
            ScheduleTime = scheduledAt,
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var actCtx = _fixture.CreateContext();
        var result = await Warp.Tests.Helpers.TestTasks.CreateScheduledJobActivation(actCtx, TimeProvider.System).ActivateWithNotifyAsync(CancellationToken.None);
        result.Activated.ShouldBe(1);

        var readCtx = _fixture.CreateContext();
        var logs = await readCtx.Set<JobLog>()
            .Where(l => l.JobId == jobId && l.EventType == "Enqueued")
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
        logs.ShouldHaveSingleItem();
        logs[0].Level.ShouldBe("Information");
        logs[0].Message.ShouldStartWith("Enqueued from Scheduled — was scheduled at ");

        // PG's timestamp(6) truncates the .NET 100-ns tick to microsecond precision, so a
        // string-equality compare on the full round-tripped ISO timestamp can disagree on the
        // last digit. Parse and compare with a microsecond tolerance — same pattern as the
        // CircuitBreaker time-precision tests.
        var emittedSchedule = DateTime.Parse(
            logs[0].Message["Enqueued from Scheduled — was scheduled at ".Length..],
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind);
        emittedSchedule.ShouldBe(scheduledAt, TimeSpan.FromMilliseconds(1));
    }

    [TimedFact]
    public async Task ActivateWithNotify_NoDueRows_WritesNoActivatedJobLog()
    {
        // Empty pass: the activation task ran but had nothing to do — must NOT write a JobLog
        // (defensive against an INSERT-without-rows regression).
        var noiseId = Guid.NewGuid();
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(new Job
        {
            Id = noiseId,
            Kind = JobKind.Job,
            CurrentState = State.Scheduled,
            Queue = "default",
            Type = "TestType",
            Message = "{}",
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow.AddMinutes(10),  // future — not due yet
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var actCtx = _fixture.CreateContext();
        var result = await Warp.Tests.Helpers.TestTasks.CreateScheduledJobActivation(actCtx, TimeProvider.System).ActivateWithNotifyAsync(CancellationToken.None);
        result.Activated.ShouldBe(0);

        // Activation never ran on this row → no Enqueued log written by the activation task.
        var readCtx = _fixture.CreateContext();
        var anyActivationLog = await readCtx.Set<JobLog>()
            .AnyAsync(l => l.JobId == noiseId && l.EventType == "Enqueued", Xunit.TestContext.Current.CancellationToken);
        anyActivationLog.ShouldBeFalse();
    }

    [TimedFact]
    public async Task ActivateWithNotify_FiresOneJobEnqueuedPerDistinctQueue()
    {
        var ctx = _fixture.CreateContext();
        var now = DateTime.UtcNow;
        foreach (var queue in new[] { "default", "default", "critical" })
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Scheduled,
                Queue = queue,
                Type = "TestType",
                Message = "{}",
                CreateTime = now.AddMinutes(-5),
                ScheduleTime = now.AddMinutes(-1),
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var transport = new RecordingTransport();
        var actCtx = _fixture.CreateContext();
        var result = await Warp.Tests.Helpers.TestTasks.CreateScheduledJobActivation(actCtx, TimeProvider.System, transport).ActivateWithNotifyAsync(CancellationToken.None);

        result.Activated.ShouldBe(3);
        transport.Published.Count.ShouldBe(2);
        transport.Published.ShouldContain(n => n.Kind == NotificationKind.JobEnqueued && n.Queue == "default");
        transport.Published.ShouldContain(n => n.Kind == NotificationKind.JobEnqueued && n.Queue == "critical");
    }

    [TimedFact]
    public async Task Activate_DueJob_DoesNotWakeBeforeCommit()
    {
        // Under the server-task host ExecuteAsync runs inside the lock transaction, so an activated row is
        // not durable when it returns. Waking a worker here sends it querying for a row it cannot see, and
        // it goes back to sleep having found nothing (§8.25 — the same bug §8.9 fixed in the recurring
        // scheduler). The wake belongs in OnCommittedAsync.
        await SeedDueScheduledJobAsync();

        var transport = new RecordingTransport();
        var signals = new ServerTaskSignals<TestContext>();
        var woken = 0;
        using var subscription = signals.Subscribe(ServerTaskSignal.JobEnqueued, () => woken++);

        var actCtx = _fixture.CreateContext();
        await using var outerTx = await actCtx.Database.BeginTransactionAsync(Xunit.TestContext.Current.CancellationToken);

        var result = await Warp.Tests.Helpers.TestTasks
            .CreateScheduledJobActivation(actCtx, TimeProvider.System, transport, signals)
            .ActivateWithNotifyAsync(CancellationToken.None);

        result.Activated.ShouldBe(1);
        woken.ShouldBe(0);
        transport.Published.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task OnCommitted_AfterActivation_FiresJobEnqueued()
    {
        await SeedDueScheduledJobAsync();

        var transport = new RecordingTransport();
        var signals = new ServerTaskSignals<TestContext>();
        var woken = 0;
        using var subscription = signals.Subscribe(ServerTaskSignal.JobEnqueued, () => woken++);

        var actCtx = _fixture.CreateContext();
        await using var outerTx = await actCtx.Database.BeginTransactionAsync(Xunit.TestContext.Current.CancellationToken);
        var task = Warp.Tests.Helpers.TestTasks.CreateScheduledJobActivation(actCtx, TimeProvider.System, transport, signals);
        await task.ActivateWithNotifyAsync(CancellationToken.None);
        await outerTx.CommitAsync(Xunit.TestContext.Current.CancellationToken);

        // Act: the host calls this once the lock transaction has committed.
        await task.OnCommittedAsync(CancellationToken.None);

        woken.ShouldBe(1);
        transport.Published.Count.ShouldBe(1);
        transport.Published[0].Kind.ShouldBe(NotificationKind.JobEnqueued);
        transport.Published[0].Queue.ShouldBe("default");
    }

    [TimedFact]
    public async Task ExecuteAsync_MoreDueJobsThanOneBatch_ActivatesTheOldestBatchAndAsksToRerun()
    {
        // Seeded newest first, so insertion order cannot stand in for ScheduleTime order.
        var now = DateTime.UtcNow;
        var notDue = await SeedScheduledJobAsync("default", now.AddMinutes(10));
        var newest = await SeedScheduledJobAsync("default", now.AddMinutes(-1));
        var middle = await SeedScheduledJobAsync("default", now.AddMinutes(-2));
        var oldest = await SeedScheduledJobAsync("default", now.AddMinutes(-3));

        var actCtx = _fixture.CreateContext();
        var message = await Warp.Tests.Helpers.TestTasks
            .CreateScheduledJobActivation(actCtx, TimeProvider.System, serverTaskBatchSize: 2)
            .ExecuteAsync(CancellationToken.None);

        // A non-null message is what makes the host rerun the task at once (RerunImmediately).
        message.ShouldNotBeNull();
        var readCtx = _fixture.CreateContext();
        var states = await readCtx.Set<Job>()
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Id, x => x.CurrentState, Xunit.TestContext.Current.CancellationToken);
        states[oldest].ShouldBe(State.Enqueued);
        states[middle].ShouldBe(State.Enqueued);
        states[newest].ShouldBe(State.Scheduled);
        states[notDue].ShouldBe(State.Scheduled);
        var logged = await readCtx.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.EventType == "Enqueued")
            .Select(x => x.JobId)
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
        logged.ShouldBe([oldest, middle], ignoreOrder: true);
    }

    [TimedFact]
    public async Task ExecuteAsync_BacklogDrainedOverSeveralPasses_LastPassDoesNotAskToRerun()
    {
        var now = DateTime.UtcNow;
        var notDue = await SeedScheduledJobAsync("default", now.AddMinutes(10));
        for (var i = 1; i <= 3; i++)
        {
            await SeedScheduledJobAsync("default", now.AddMinutes(-i));
        }

        // What the host does: run the task again while a pass returns a message. A pass is a fresh scope.
        var messages = new List<string?>();
        string? message;
        do
        {
            message = await Warp.Tests.Helpers.TestTasks
                .CreateScheduledJobActivation(_fixture.CreateContext(), TimeProvider.System, serverTaskBatchSize: 2)
                .ExecuteAsync(CancellationToken.None);
            messages.Add(message);
        }
        while (message != null && messages.Count < 10);

        // Two passes that activated (2, then 1) ask to rerun; the pass that finds nothing due ends the drain.
        messages.Count.ShouldBe(3);
        messages[0].ShouldNotBeNull();
        messages[1].ShouldNotBeNull();
        messages[2].ShouldBeNull();
        var readCtx = _fixture.CreateContext();
        var scheduled = await readCtx.Set<Job>()
            .AsNoTracking()
            .Where(x => x.CurrentState == State.Scheduled)
            .Select(x => x.Id)
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
        scheduled.ShouldBe([notDue]);
    }

    [TimedFact]
    public async Task OnCommitted_EachBatchOfABacklog_AnnouncesItsOwnQueues()
    {
        // The two oldest are on "first", the third on "second": with a batch of two, each pass's wake names
        // only the queues it activated, and fires after that pass commits.
        var now = DateTime.UtcNow;
        await SeedScheduledJobAsync("first", now.AddMinutes(-3));
        await SeedScheduledJobAsync("first", now.AddMinutes(-2));
        await SeedScheduledJobAsync("second", now.AddMinutes(-1));

        var firstPass = await RunPassInTransactionAsync();
        var secondPass = await RunPassInTransactionAsync();

        firstPass.Select(x => x.Queue).ShouldBe(["first"]);
        secondPass.Select(x => x.Queue).ShouldBe(["second"]);
        firstPass.Concat(secondPass).ShouldAllBe(x => x.Kind == NotificationKind.JobEnqueued);
    }

    private async Task<List<Notification>> RunPassInTransactionAsync()
    {
        var transport = new RecordingTransport();
        var actCtx = _fixture.CreateContext();
        var task = Warp.Tests.Helpers.TestTasks.CreateScheduledJobActivation(
            actCtx,
            TimeProvider.System,
            transport,
            serverTaskBatchSize: 2);
        await using (var tx = await actCtx.Database.BeginTransactionAsync(Xunit.TestContext.Current.CancellationToken))
        {
            await task.ExecuteAsync(CancellationToken.None);
            transport.Published.ShouldBeEmpty();
            await tx.CommitAsync(Xunit.TestContext.Current.CancellationToken);
        }

        await task.OnCommittedAsync(CancellationToken.None);

        return transport.Published;
    }

    private async Task<Guid> SeedScheduledJobAsync(string queue, DateTime scheduleTime)
    {
        var ctx = _fixture.CreateContext();
        var id = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = id,
            Kind = JobKind.Job,
            CurrentState = State.Scheduled,
            Queue = queue,
            Type = "TestType",
            Message = "{}",
            CreateTime = scheduleTime.AddMinutes(-5),
            ScheduleTime = scheduleTime,
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        return id;
    }

    private async Task SeedDueScheduledJobAsync()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Scheduled,
            Queue = "default",
            Type = "TestType",
            Message = "{}",
            CreateTime = DateTime.UtcNow.AddMinutes(-5),
            ScheduleTime = DateTime.UtcNow.AddMinutes(-1),
        });

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
    }

    private sealed class RecordingTransport : IWarpNotificationTransport
    {
        public List<Notification> Published { get; } = [];

        public Task PublishAsync(NotificationKind kind, string? queue, CancellationToken ct)
        {
            Published.Add(new Notification(kind, queue));
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<Notification> ListenAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            yield break;
        }

        public Task ListenerReady { get; } = Task.CompletedTask;
    }
}
