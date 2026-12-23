using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Concurrency;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Handlers;
using Warp.Core.NoRestart;
using Warp.Core.Notifications;
using Warp.Core.Webhooks;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker.Services;

namespace Warp.Tests.Reliability;

/// <summary>
/// #577: StaleJobRecovery ends a job Failed once it has already requeued it <c>MaxJobRecoveries</c> times
/// since its last manual requeue, counted from the job's own Requeued log rows.
/// </summary>
[GenerateDatabaseTests]
public abstract class StaleJobRecoveryLimitTestsBase : IAsyncLifetime
{
    private const string RecoveryRequeueMessage = "Requeued by crash recovery — worker stopped responding";

    private readonly IDatabaseFixture _fixture;

    protected StaleJobRecoveryLimitTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task RecoverStaleJobs_RecoveredAsOftenAsTheLimit_EndsFailedWithTheRecoveryLimitReason()
    {
        var jobId = await SeedStaleJobAsync(recoveries: 3);

        var result = await Recovery(maxJobRecoveries: 3).RecoverStaleJobsAsync(CancellationToken.None);

        result.Failed.ShouldBe(1);
        result.LimitReached.ShouldBe(1);
        result.Requeued.ShouldBe(0);

        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FindAsync([jobId], Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        job.CurrentState.ShouldBe(State.Failed);
        job.ExpireAt.ShouldBeNull();
        job.CurrentWorkerId.ShouldBeNull();
        job.LastKeepAlive.ShouldBeNull();

        var log = await readCtx.Set<JobLog>()
            .Where(x => x.JobId == jobId)
            .Where(x => x.EventType == "Failed")
            .SingleAsync(Xunit.TestContext.Current.CancellationToken);
        log.Level.ShouldBe("Error");
        log.Message.ShouldBe("Failed by crash recovery — its worker stopped responding again after crash recovery had requeued it 3 times (MaxJobRecoveries = 3)");

        var counters = await readCtx.Set<Counter>()
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
        var lifetime = counters.Where(x => x.Key.Count(y => y == ':') == 1).ToList();
        lifetime.Select(x => x.Key).ShouldBe(["stats:failed", "stats:failed-recovery-limit"], ignoreOrder: true);
        lifetime.ShouldAllBe(x => x.Value == 1);
        counters.Count.ShouldBe(4, "each key comes with its hourly bucket");
    }

    [TimedFact]
    public async Task RecoverStaleJobs_RecoveredFewerTimesThanTheLimit_Requeued()
    {
        var jobId = await SeedStaleJobAsync(recoveries: 2);

        var result = await Recovery(maxJobRecoveries: 3).RecoverStaleJobsAsync(CancellationToken.None);

        result.Requeued.ShouldBe(1);
        result.LimitReached.ShouldBe(0);
        (await StateOfAsync(jobId)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RecoverStaleJobs_NoLimit_RequeuedWhateverTheCount()
    {
        var jobId = await SeedStaleJobAsync(recoveries: 10);

        var result = await Recovery(maxJobRecoveries: null).RecoverStaleJobsAsync(CancellationToken.None);

        result.Requeued.ShouldBe(1);
        (await StateOfAsync(jobId)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RecoverStaleJobs_ManualRequeueAfterTheRecoveries_CountStartsAgain()
    {
        var jobId = await SeedStaleJobAsync(recoveries: 3, manualRequeueAfter: true);

        var result = await Recovery(maxJobRecoveries: 3).RecoverStaleJobsAsync(CancellationToken.None);

        result.Requeued.ShouldBe(1);
        (await StateOfAsync(jobId)).ShouldBe(State.Enqueued);
    }

    // The manual requeue is the real command, not a seeded row: its Requeued row must restart the count.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoverStaleJobs_StaleAgainAfterARealManualRequeue_CountStartsAgain(bool bulk)
    {
        var jobId = await SeedStaleJobAsync(recoveries: 3);
        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.CurrentState, State.Failed).SetProperty(y => y.LastKeepAlive, (DateTime?)null), Xunit.TestContext.Current.CancellationToken);
        var commands = TestTasks.CreateJobCommandService(_fixture.CreateContext());
        if (bulk)
        {
            (await commands.BulkRequeueJobs([jobId])).Succeeded.ShouldBe(1);
        }
        else
        {
            await commands.RequeueJob(jobId);
        }

        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.CurrentState, State.Processing).SetProperty(y => y.LastKeepAlive, DateTime.UtcNow.AddMinutes(-10)), Xunit.TestContext.Current.CancellationToken);

        var result = await Recovery(maxJobRecoveries: 3).RecoverStaleJobsAsync(CancellationToken.None);

        result.Requeued.ShouldBe(1);
        result.LimitReached.ShouldBe(0);
        (await StateOfAsync(jobId)).ShouldBe(State.Enqueued);
    }

    // The count is read 1,000 ids a statement: every job here is at the limit, so whichever job the pass puts in the
    // second statement must be counted too. The 1,001 rows are the statement boundary, not a concurrency spray.
    [TimedFact]
    public async Task RecoverStaleJobs_MoreJobsAtTheLimitThanOneCountStatement_EndsEveryOneFailed()
    {
        const int jobs = 1_001;
        var start = DateTime.UtcNow.AddHours(-2);
        await using (var ctx = _fixture.CreateContext())
        {
            for (var n = 0; n < jobs; n++)
            {
                var jobId = Guid.NewGuid();
                ctx.Set<Job>().Add(new Job
                {
                    Id = jobId,
                    Kind = JobKind.Job,
                    CurrentState = State.Processing,
                    CreateTime = start,
                    ScheduleTime = start,
                    Queue = "default",
                    LastKeepAlive = DateTime.UtcNow.AddMinutes(-10),
                });
                for (var i = 1; i <= 3; i++)
                {
                    ctx.Set<JobLog>().Add(new JobLog
                    {
                        JobId = jobId,
                        EventType = "Requeued",
                        Level = "Warning",
                        Timestamp = start.AddMinutes(i * 6),
                        Message = RecoveryRequeueMessage,
                    });
                }
            }

            await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        }

        var result = await Recovery(maxJobRecoveries: 3).RecoverStaleJobsAsync(CancellationToken.None);

        result.LimitReached.ShouldBe(jobs);
        result.Requeued.ShouldBe(0);
        (await _fixture.CreateContext().Set<Job>().CountAsync(x => x.CurrentState == State.Failed, Xunit.TestContext.Current.CancellationToken)).ShouldBe(jobs);
    }

    [TimedFact]
    public async Task RecoverStaleJobs_RecoveriesAfterAManualRequeue_CountedFromIt()
    {
        var jobId = await SeedStaleJobAsync(recoveries: 3, manualRequeueBefore: true);

        var result = await Recovery(maxJobRecoveries: 3).RecoverStaleJobsAsync(CancellationToken.None);

        result.LimitReached.ShouldBe(1);
        (await StateOfAsync(jobId)).ShouldBe(State.Failed);
    }

    [TimedFact]
    public async Task RecoverStaleJobs_Requeued_StampsTheWaitTheLimitAllows()
    {
        var jobId = await SeedStaleJobAsync(recoveries: 0, metadata: "{\"ConcurrencyKey\":\"k\"}");
        var before = DateTime.UtcNow;

        await Recovery(maxJobRecoveries: 3).RecoverStaleJobsAsync(CancellationToken.None);

        var job = await _fixture.CreateContext().Set<Job>().FindAsync([jobId], Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        var metadata = MetadataSerializer.Deserialize(job.Metadata);
        metadata["ConcurrencyKey"].ShouldBe("k");
        RecoveryStamp.IsStamped(metadata, out var waitUntil).ShouldBeTrue();
        waitUntil.ShouldNotBeNull();
        waitUntil.Value.ShouldBeInRange(before.AddMinutes(15).AddSeconds(-5), DateTime.UtcNow.AddMinutes(15).AddSeconds(5));
    }

    [TimedFact]
    public async Task RecoverStaleJobs_NoLimit_StampsAWaitWithNoEnd()
    {
        var jobId = await SeedStaleJobAsync(recoveries: 0);

        await Recovery(maxJobRecoveries: null).RecoverStaleJobsAsync(CancellationToken.None);

        var job = await _fixture.CreateContext().Set<Job>().FindAsync([jobId], Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        RecoveryStamp.IsStamped(MetadataSerializer.Deserialize(job.Metadata), out var waitUntil).ShouldBeTrue();
        waitUntil.ShouldBeNull();
    }

    [TimedFact]
    public async Task RecoverStaleJobs_AttemptsRescheduledByTheirKeyAfterARecovery_NotCounted()
    {
        // #585: a recovered attempt refused by its key is rescheduled with a Scheduled row, never a Requeued one, so it
        // neither counts toward the limit nor restarts the count.
        var jobId = await SeedStaleJobAsync(recoveries: 1);
        var ctx = _fixture.CreateContext();
        for (var i = 1; i <= 3; i++)
        {
            ctx.Set<JobLog>().Add(new JobLog
            {
                JobId = jobId,
                EventType = "Scheduled",
                Level = "Information",
                Timestamp = DateTime.UtcNow.AddMinutes(-30 + i),
                Message = "Rescheduled — 'k' full (1 slots) after crash recovery; an earlier run may still hold it",
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var atTwo = await Recovery(maxJobRecoveries: 2).RecoverStaleJobsAsync(CancellationToken.None);

        atTwo.Requeued.ShouldBe(1, "one recovery so far, under a limit of two");
    }

    [TimedFact]
    public async Task RecoverStaleJobs_RetriesAndHandBacksOnly_NotCounted()
    {
        var jobId = await SeedStaleJobAsync(recoveries: 0);
        var ctx = _fixture.CreateContext();
        var start = DateTime.UtcNow.AddHours(-1);
        for (var i = 0; i < 4; i++)
        {
            ctx.Set<JobLog>().Add(new JobLog { JobId = jobId, EventType = "Enqueued", Level = "Warning", Timestamp = start.AddMinutes(i), Message = "retry" });
            ctx.Set<JobLog>().Add(new JobLog { JobId = jobId, EventType = "Scheduled", Level = "Warning", Timestamp = start.AddMinutes(i), Message = "retry" });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var result = await Recovery(maxJobRecoveries: 1).RecoverStaleJobsAsync(CancellationToken.None);

        result.Requeued.ShouldBe(1);
        (await StateOfAsync(jobId)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RecoverStaleJobs_NoRestartJobAtTheLimit_KeepsTheOptedOutEnding()
    {
        var jobId = await SeedStaleJobAsync(recoveries: 3, metadata: SerializeCanBeRestarted(false));

        var result = await Recovery(maxJobRecoveries: 3).RecoverStaleJobsAsync(CancellationToken.None);

        result.Failed.ShouldBe(1);
        result.LimitReached.ShouldBe(0);
        var readCtx = _fixture.CreateContext();
        var log = await readCtx.Set<JobLog>()
            .Where(x => x.JobId == jobId)
            .Where(x => x.EventType == "Failed")
            .SingleAsync(Xunit.TestContext.Current.CancellationToken);
        log.Message.ShouldBe("Failed by crash recovery — job opted out of restart");
        var keys = await readCtx.Set<Counter>()
            .Select(x => x.Key)
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
        keys.ShouldContain("stats:failed");
        keys.ShouldNotContain("stats:failed-recovery-limit");
    }

    [TimedFact]
    public async Task RecoverStaleJobs_PendingCancelAtTheLimit_EndsCancelled()
    {
        var jobId = await SeedStaleJobAsync(recoveries: 3, cancellation: CancellationMode.GracefulFail);

        var result = await Recovery(maxJobRecoveries: 3).RecoverStaleJobsAsync(CancellationToken.None);

        result.LimitReached.ShouldBe(0);
        (await StateOfAsync(jobId)).ShouldBe(State.Failed);
        var keys = await _fixture.CreateContext().Set<Counter>()
            .Select(x => x.Key)
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
        keys.ShouldContain("stats:failed-cancelled");
        keys.ShouldNotContain("stats:failed-recovery-limit");
    }

    [TimedFact]
    public async Task RecoverStaleJobs_PendingDeleteAtTheLimit_EndsDeleted()
    {
        var jobId = await SeedStaleJobAsync(recoveries: 3, cancellation: CancellationMode.Graceful);

        var result = await Recovery(maxJobRecoveries: 3).RecoverStaleJobsAsync(CancellationToken.None);

        result.Deleted.ShouldBe(1);
        result.LimitReached.ShouldBe(0);
        (await StateOfAsync(jobId)).ShouldBe(State.Deleted);
    }

    [TimedFact]
    public async Task RecoverStaleJobs_TwoJobsEitherSideOfTheLimit_EachEndsByItsOwnCount()
    {
        var atLimit = await SeedStaleJobAsync(recoveries: 3);
        var below = await SeedStaleJobAsync(recoveries: 1);

        var result = await Recovery(maxJobRecoveries: 3).RecoverStaleJobsAsync(CancellationToken.None);

        result.LimitReached.ShouldBe(1);
        result.Requeued.ShouldBe(1);
        (await StateOfAsync(atLimit)).ShouldBe(State.Failed);
        (await StateOfAsync(below)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RecoverStaleJobs_WebhookExecutorPastTheLimit_RequeuedAsBefore()
    {
        // The delivery row carries its own attempt budget; failing its executor would strand a pending exhausted
        // callback, or hand a Pending delivery to a fresh executor with no recovery history.
        var jobId = await SeedStaleJobAsync(recoveries: 5, type: typeof(ExecuteWebhookDelivery).AssemblyQualifiedName);

        var result = await Recovery(maxJobRecoveries: 3).RecoverStaleJobsAsync(CancellationToken.None);

        result.Requeued.ShouldBe(1);
        result.LimitReached.ShouldBe(0);
        (await StateOfAsync(jobId)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task OnCommitted_AfterAJobFailedAtTheLimit_NamesItAndItsParent()
    {
        var parentId = Guid.NewGuid();
        var jobId = await SeedStaleJobAsync(recoveries: 3, parentJobId: parentId);
        var transport = new RecordingNotificationTransport();
        var signals = new ServerTaskSignals<TestContext>();
        var ctx = _fixture.CreateContext();
        await using var outerTx = await ctx.Database.BeginTransactionAsync(Xunit.TestContext.Current.CancellationToken);
        var recovery = TestTasks.CreateStaleJobRecovery(ctx, TimeProvider.System, TimeSpan.FromMinutes(5), signals: signals, transport: transport, maxJobRecoveries: 3);
        await recovery.RecoverStaleJobsAsync(CancellationToken.None);
        await outerTx.CommitAsync(Xunit.TestContext.Current.CancellationToken);

        await recovery.OnCommittedAsync(CancellationToken.None);

        transport.Published.Count.ShouldBe(1);
        transport.Published[0].Kind.ShouldBe(NotificationKind.JobFinalized);
        transport.Published[0].Queue.ShouldBe(FinalizedParentsPayload.Encode(parentId, jobId));
    }

    private static string SerializeCanBeRestarted(bool value)
    {
        var dict = new Dictionary<string, object>();
        var meta = MetadataFactory.Create<ICanBeRestartedMetadata>(dict);
        meta.CanBeRestarted = value;

        return MetadataSerializer.Serialize((Dictionary<string, object>)(object)meta)!;
    }

    private StaleJobRecovery<TestContext> Recovery(int? maxJobRecoveries) =>
        TestTasks.CreateStaleJobRecovery(_fixture.CreateContext(), TimeProvider.System, TimeSpan.FromMinutes(5), maxJobRecoveries: maxJobRecoveries);

    private async Task<State> StateOfAsync(Guid jobId)
    {
        var job = await _fixture.CreateContext().Set<Job>().FindAsync([jobId], Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();

        return job.CurrentState;
    }

    // A stale Processing job with the Requeued rows earlier recoveries left, and optionally a manual requeue
    // before or after them, as RequeueJob writes it.
    private async Task<Guid> SeedStaleJobAsync(
        int recoveries,
        bool manualRequeueBefore = false,
        bool manualRequeueAfter = false,
        string? metadata = null,
        CancellationMode cancellation = CancellationMode.None,
        Guid? parentJobId = null,
        string? type = null)
    {
        var ctx = _fixture.CreateContext();
        var jobId = Guid.NewGuid();
        var start = DateTime.UtcNow.AddHours(-2);
        if (parentJobId is { } parent)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = parent,
                Kind = JobKind.Batch,
                CurrentState = State.Processing,
                CreateTime = start,
                ScheduleTime = start,
                Queue = "default",
            });
        }

        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Processing,
            CancellationMode = cancellation,
            CreateTime = start,
            ScheduleTime = start,
            Queue = "default",
            LastKeepAlive = DateTime.UtcNow.AddMinutes(-10),
            Metadata = metadata,
            ParentJobId = parentJobId,
            Type = type,
        });

        if (manualRequeueBefore)
        {
            ctx.Set<JobLog>().Add(ManualRequeue(jobId, start));
        }

        for (var i = 1; i <= recoveries; i++)
        {
            ctx.Set<JobLog>().Add(new JobLog
            {
                JobId = jobId,
                EventType = "Requeued",
                Level = "Warning",
                Timestamp = start.AddMinutes(i * 6),
                Message = RecoveryRequeueMessage,
            });
        }

        if (manualRequeueAfter)
        {
            ctx.Set<JobLog>().Add(ManualRequeue(jobId, start.AddMinutes(90)));
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        return jobId;
    }

    private static JobLog ManualRequeue(Guid jobId, DateTime at) =>
        new()
        {
            JobId = jobId,
            EventType = "Requeued",
            Level = "Information",
            Timestamp = at,
            Message = $"Job {jobId} was requeued",
        };

    private sealed class RecordingNotificationTransport : IWarpNotificationTransport
    {
        public List<(NotificationKind Kind, string? Queue)> Published { get; } = [];

        public Task ListenerReady { get; } = Task.CompletedTask;

        public Task PublishAsync(NotificationKind kind, string? queue, CancellationToken ct)
        {
            Published.Add((kind, queue));

            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<Notification> ListenAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();

            yield break;
        }
    }
}
