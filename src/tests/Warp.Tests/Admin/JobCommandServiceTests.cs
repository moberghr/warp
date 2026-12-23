using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Concurrency;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.Admin;

[GenerateDatabaseTests]
public abstract class JobCommandServiceTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected JobCommandServiceTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task DeleteJob_SetsStateToDeleted()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.DeleteJob(jobId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstOrDefaultAsync(j => j.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        job.CurrentState.ShouldBe(State.Deleted);
    }

    // Rule 6.11: a deleted child can be what completes its message, and the Orchestrator only checks
    // the parents a wake names, so a delete has to name them.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteJob_ChildOfAMessage_NamesTheParentForTheOrchestrator(bool bulk)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var now = DateTime.UtcNow;
        var message = new Job { Id = Guid.NewGuid(), Kind = JobKind.Message, CurrentState = State.Processing, CreateTime = now, ScheduleTime = now, Queue = "default" };
        var child = new Job { Id = Guid.NewGuid(), Kind = JobKind.Job, CurrentState = State.Enqueued, ParentJobId = message.Id, CreateTime = now, ScheduleTime = now, Queue = "default" };
        await using (var seed = _fixture.CreateContext())
        {
            seed.Set<Job>().AddRange(message, child);
            await seed.SaveChangesAsync(ct);
        }

        var signals = new ServerTaskSignals<TestContext>();
        signals.TakeFinalizedParents(TimeSpan.FromDays(1));
        var wakes = 0;
        using var subscription = signals.Subscribe(ServerTaskSignal.JobFinalized, () => wakes++);
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext(), signals: signals);

        if (bulk)
        {
            await svc.BulkDeleteJobs([child.Id]);
        }
        else
        {
            await svc.DeleteJob(child.Id);
        }

        wakes.ShouldBe(1);
        var (parents, sweep) = signals.TakeFinalizedParents(TimeSpan.FromDays(1));
        parents.ShouldBe([message.Id]);
        sweep.ShouldBeFalse();
    }

    [TimedFact]
    public async Task DeleteJob_SetsExpireAt()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.DeleteJob(jobId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstOrDefaultAsync(j => j.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        job.ExpireAt.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task DeleteJob_CreatesDeletedLog()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.DeleteJob(jobId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var logs = await readCtx.Set<JobLog>().Where(l => l.JobId == jobId).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        logs.ShouldContain(l => l.EventType == "Deleted");
    }

    [TimedFact]
    public async Task DeleteJob_AlreadyDeleted_NoOp()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Deleted,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ExpireAt = DateTime.UtcNow.AddDays(1),
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act & Assert — should not throw
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.DeleteJob(jobId);

        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstOrDefaultAsync(j => j.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        job.CurrentState.ShouldBe(State.Deleted);
    }

    [TimedFact]
    public async Task RequeueJob_SetsStateToEnqueued()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Failed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.RequeueJob(jobId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstOrDefaultAsync(j => j.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        job.CurrentState.ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RequeueJob_ClearsExpireAt()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Failed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ExpireAt = DateTime.UtcNow.AddDays(1),
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.RequeueJob(jobId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstOrDefaultAsync(j => j.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        job.ExpireAt.ShouldBeNull();
    }

    [TimedFact]
    public async Task RequeueJob_WithMessageParent_ResetsParentToProcessing()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();

        ctx.Set<Job>().Add(new Job
        {
            Id = parentId,
            Kind = JobKind.Message,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ExpireAt = DateTime.UtcNow.AddDays(1),
        });
        ctx.Set<Job>().Add(new Job
        {
            Id = childId,
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ParentJobId = parentId,
            ExpireAt = DateTime.UtcNow.AddDays(1),
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.RequeueJob(childId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var parent = await readCtx.Set<Job>().FirstOrDefaultAsync(j => j.Id == parentId, Xunit.TestContext.Current.CancellationToken);
        parent.ShouldNotBeNull();
        parent.CurrentState.ShouldBe(State.Processing);
    }

    [TimedFact]
    public async Task RequeueJob_ContinuationOfACompletedJob_LeavesTheParentCompleted()
    {
        // Nothing ends a job reopened as Processing (the Orchestrator ends messages and batches only, stale recovery
        // needs a keep-alive), so a requeued continuation must not reopen the job it hangs off.
        var (parentId, childId) = await SeedContinuationOfACompletedJobAsync();

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.RequeueJob(childId);

        await AssertParentStillCompletedAsync(parentId, childId);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_ContinuationOfACompletedJob_LeavesTheParentCompleted()
    {
        var (parentId, childId) = await SeedContinuationOfACompletedJobAsync();

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.BulkRequeueJobs([childId]);

        await AssertParentStillCompletedAsync(parentId, childId);
    }

    [TimedFact]
    public async Task RequeueFailedJobsByType_ContinuationOfACompletedJob_LeavesTheParentCompleted()
    {
        var (parentId, childId) = await SeedContinuationOfACompletedJobAsync();

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.RequeueFailedJobsByType("ContinuationType");

        await AssertParentStillCompletedAsync(parentId, childId);
    }

    [TimedFact]
    public async Task RequeueJob_WithBatchParent_ResetsParentToAwaiting()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();

        ctx.Set<Job>().Add(new Job
        {
            Id = parentId,
            Kind = JobKind.Batch,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            JobCount = 1,
            ExpireAt = DateTime.UtcNow.AddDays(1),
        });
        ctx.Set<Job>().Add(new Job
        {
            Id = childId,
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ParentJobId = parentId,
            ExpireAt = DateTime.UtcNow.AddDays(1),
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.RequeueJob(childId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var parent = await readCtx.Set<Job>().FirstOrDefaultAsync(j => j.Id == parentId, Xunit.TestContext.Current.CancellationToken);
        parent.ShouldNotBeNull();
        parent.CurrentState.ShouldBe(State.Awaiting);
    }

    [TimedFact]
    public async Task RequeueJob_MessageSpawnedJob_KeepsHandlerType()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        const string handlerType = "Some.Handler.Type, SomeAssembly";

        ctx.Set<Job>().Add(new Job
        {
            Id = parentId,
            Kind = JobKind.Message,
            CurrentState = State.Processing,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        ctx.Set<Job>().Add(new Job
        {
            Id = childId,
            Kind = JobKind.Job,
            CurrentState = State.Failed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ParentJobId = parentId,
            HandlerType = handlerType,
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.RequeueJob(childId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstOrDefaultAsync(j => j.Id == childId, Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        job.HandlerType.ShouldBe(handlerType);
    }

    [TimedFact]
    public async Task RequeueJob_DirectJob_ClearsHandlerType()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var jobId = Guid.NewGuid();

        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Failed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            HandlerType = "Some.Handler.Type, SomeAssembly",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.RequeueJob(jobId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstOrDefaultAsync(j => j.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        job.HandlerType.ShouldBeNull();
    }

    [TimedFact]
    public async Task BulkDeleteJobs_DeletesMultiple()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        foreach (var id in ids)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = id,
                Kind = JobKind.Job,
                CurrentState = State.Completed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkDeleteJobs(ids);

        // Assert
        result.Succeeded.ShouldBe(3);
        var readCtx = _fixture.CreateContext();
        var jobs = await readCtx.Set<Job>().Where(j => ids.Contains(j.Id)).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        jobs.ShouldAllBe(j => j.CurrentState == State.Deleted);
    }

    [TimedFact]
    public async Task BulkDeleteJobs_MixedStates_DeletesAllAndUpdatesCounters()
    {
        var ctx = _fixture.CreateContext();
        var completedId = Guid.NewGuid();
        var failedId = Guid.NewGuid();
        var enqueuedId = Guid.NewGuid();
        var scheduledId = Guid.NewGuid();

        ctx.Set<Job>().Add(new Job { Id = completedId, Kind = JobKind.Job, CurrentState = State.Completed, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow, Queue = "default" });
        ctx.Set<Job>().Add(new Job { Id = failedId, Kind = JobKind.Job, CurrentState = State.Failed, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow, Queue = "default" });
        ctx.Set<Job>().Add(new Job { Id = enqueuedId, Kind = JobKind.Job, CurrentState = State.Enqueued, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow, Queue = "default" });
        ctx.Set<Job>().Add(new Job { Id = scheduledId, Kind = JobKind.Job, CurrentState = State.Scheduled, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow.AddHours(1), Queue = "default" });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkDeleteJobs([completedId, failedId, enqueuedId, scheduledId]);

        result.Succeeded.ShouldBe(4);
        result.Skipped.ShouldBe(0);

        var readCtx = _fixture.CreateContext();
        var jobs = await readCtx.Set<Job>().Where(j => new[] { completedId, failedId, enqueuedId, scheduledId }.Contains(j.Id)).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        jobs.ShouldAllBe(j => j.CurrentState == State.Deleted);
        jobs.ShouldAllBe(j => j.ExpireAt != null);

        // Aggregated counters: +4 deleted. Source-state counters are NOT rewritten — those jobs really did
        // succeed / fail, and deleting them later does not un-happen it. stats: keys are append-only.
        var counters = await readCtx.Set<Counter>().ToListAsync(Xunit.TestContext.Current.CancellationToken);
        AssertAppendOnly(counters);
        counters.Where(c => string.Equals(c.Key, "stats:deleted", StringComparison.Ordinal)).Sum(c => c.Value).ShouldBe(4);
        counters.Where(c => string.Equals(c.Key, "stats:succeeded", StringComparison.Ordinal)).Sum(c => c.Value).ShouldBe(0);
        counters.Where(c => string.Equals(c.Key, "stats:failed", StringComparison.Ordinal)).Sum(c => c.Value).ShouldBe(0);
    }

    [TimedFact]
    public async Task BulkDeleteJobs_ProcessingJob_SignalsGracefulCancellation()
    {
        var ctx = _fixture.CreateContext();
        var processingId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = processingId,
            Kind = JobKind.Job,
            CurrentState = State.Processing,
            CancellationMode = CancellationMode.None,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkDeleteJobs([processingId]);

        result.Succeeded.ShouldBe(1);

        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstAsync(j => j.Id == processingId, Xunit.TestContext.Current.CancellationToken);
        job.CurrentState.ShouldBe(State.Processing);
        job.CancellationMode.ShouldBe(CancellationMode.Graceful);

        var logs = await readCtx.Set<JobLog>().Where(l => l.JobId == processingId).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        logs.ShouldContain(l => l.EventType == "CancellationRequested");
    }

    [TimedFact]
    public async Task BulkDeleteJobs_AlreadyDeleted_CountedAsSucceeded()
    {
        var ctx = _fixture.CreateContext();
        var deletedId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = deletedId,
            Kind = JobKind.Job,
            CurrentState = State.Deleted,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ExpireAt = DateTime.UtcNow.AddDays(1),
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkDeleteJobs([deletedId]);

        result.Succeeded.ShouldBe(1);
        result.Skipped.ShouldBe(0);
    }

    [TimedFact]
    public async Task BulkDeleteJobs_DuplicateIds_CountedAsSucceeded()
    {
        // Matches 1-by-1: DeleteJob(A); DeleteJob(A) returns silently because state is already
        // Deleted, both count as Succeeded. Bulk dedupes the input and credits the duplicate.
        var ctx = _fixture.CreateContext();
        var id = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job { Id = id, Kind = JobKind.Job, CurrentState = State.Failed, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow, Queue = "default" });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkDeleteJobs([id, id, id]);

        result.Succeeded.ShouldBe(3);
        result.Skipped.ShouldBe(0);

        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstAsync(j => j.Id == id, Xunit.TestContext.Current.CancellationToken);
        job.CurrentState.ShouldBe(State.Deleted);

        // Counter must reflect a single delete, not three.
        var counters = await readCtx.Set<Counter>().ToListAsync(Xunit.TestContext.Current.CancellationToken);
        AssertAppendOnly(counters);
        counters.Where(c => string.Equals(c.Key, "stats:deleted", StringComparison.Ordinal)).Sum(c => c.Value).ShouldBe(1);
        counters.Where(c => string.Equals(c.Key, "stats:failed", StringComparison.Ordinal)).Sum(c => c.Value).ShouldBe(0);
    }

    [TimedFact]
    public async Task BulkDeleteJobs_PhantomIds_CountedAsSkipped()
    {
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkDeleteJobs([Guid.NewGuid(), Guid.NewGuid()]);

        result.Succeeded.ShouldBe(0);
        result.Skipped.ShouldBe(2);
    }

    [TimedFact]
    public async Task BulkDeleteJobs_LargeBatch_DeletesAll()
    {
        var ctx = _fixture.CreateContext();
        var ids = Enumerable.Range(0, 1200).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            ctx.Set<Job>().Add(new Job { Id = id, Kind = JobKind.Job, CurrentState = State.Failed, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow, Queue = "default" });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkDeleteJobs(ids);

        result.Succeeded.ShouldBe(1200);

        var readCtx = _fixture.CreateContext();
        var remainingNonDeleted = await readCtx.Set<Job>()
            .Where(j => ids.Contains(j.Id))
            .Where(j => j.CurrentState != State.Deleted)
            .CountAsync(Xunit.TestContext.Current.CancellationToken);
        remainingNonDeleted.ShouldBe(0);
    }

    [TimedFact]
    public async Task BulkDeleteJobs_ConcurrentRequeue_NeverCorruptsState()
    {
        // Concurrent Bulk Delete + Single Requeue on the same Failed job: each transition is
        // atomic (DB row lock + conditional UPDATE / SELECT FOR UPDATE), so the final state
        // is always one of {Deleted, Enqueued} — never a torn write.
        var ctx = _fixture.CreateContext();
        var ids = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            ctx.Set<Job>().Add(new Job { Id = id, Kind = JobKind.Job, CurrentState = State.Failed, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow, Queue = "default" });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // On the context the dashboard really uses: Warp's own (rule 2.14), the run id a concurrency token on it.
        await using var host = AddWarpOnlyTestHost.Build(_fixture);

        var deleteTask = InScopeAsync(host, x => x.BulkDeleteJobs(ids));
        var requeueTasks = ids.Select(id => Task.Run(async () =>
        {
            // A scope (a lease of the context) per task — DbContext is not thread-safe.
            // No catch: a requeue that loses the race finds the row Deleted and is a no-op, it does
            // not throw. An exception here (a deadlock, a torn update) is the failure under test.
            await InScopeAsync(host, x => x.RequeueJob(id));
        }));

        await Task.WhenAll([deleteTask, .. requeueTasks]);

        var readCtx = _fixture.CreateContext();
        var jobs = await readCtx.Set<Job>().Where(j => ids.Contains(j.Id)).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        jobs.Count.ShouldBe(50);
        jobs.ShouldAllBe(j => j.CurrentState == State.Deleted || j.CurrentState == State.Enqueued);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_RequeuesMultiple()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        foreach (var id in ids)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = id,
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkRequeueJobs(ids);

        // Assert
        result.Succeeded.ShouldBe(3);
        var readCtx = _fixture.CreateContext();
        var jobs = await readCtx.Set<Job>().Where(j => ids.Contains(j.Id)).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        jobs.ShouldAllBe(j => j.CurrentState == State.Enqueued);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_MessageParent_KeepsHandlerTypeAndBumpsParentOnce()
    {
        // Many children of a single Message parent — the optimized path locks the parent once
        // and bumps JobCount by N (not N parent-locks).
        var ctx = _fixture.CreateContext();
        var parentId = Guid.NewGuid();
        var childIds = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        const string handlerType = "Some.Handler.Type, SomeAssembly";

        ctx.Set<Job>().Add(new Job
        {
            Id = parentId,
            Kind = JobKind.Message,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            JobCount = 0,
            ExpireAt = DateTime.UtcNow.AddDays(1),
        });
        foreach (var id in childIds)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = id,
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                ParentJobId = parentId,
                HandlerType = handlerType,
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkRequeueJobs(childIds);

        result.Succeeded.ShouldBe(5);

        var readCtx = _fixture.CreateContext();
        var children = await readCtx.Set<Job>().Where(j => childIds.Contains(j.Id)).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        children.ShouldAllBe(j => j.CurrentState == State.Enqueued);
        children.ShouldAllBe(j => j.HandlerType == handlerType);

        var parent = await readCtx.Set<Job>().FirstAsync(j => j.Id == parentId, Xunit.TestContext.Current.CancellationToken);
        parent.JobCount.ShouldBe(5);
        parent.CurrentState.ShouldBe(State.Processing);
        parent.ExpireAt.ShouldBeNull();
    }

    [TimedFact]
    public async Task BulkRequeueJobs_BatchParent_FlipsParentToAwaiting()
    {
        var ctx = _fixture.CreateContext();
        var parentId = Guid.NewGuid();
        var childIds = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();

        ctx.Set<Job>().Add(new Job
        {
            Id = parentId,
            Kind = JobKind.Batch,
            CurrentState = State.Failed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            JobCount = 0,
        });
        foreach (var id in childIds)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = id,
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                ParentJobId = parentId,
                HandlerType = "ignored.for.batch",
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.BulkRequeueJobs(childIds);

        var readCtx = _fixture.CreateContext();
        var parent = await readCtx.Set<Job>().FirstAsync(j => j.Id == parentId, Xunit.TestContext.Current.CancellationToken);
        parent.JobCount.ShouldBe(3);
        parent.CurrentState.ShouldBe(State.Awaiting);

        // Batch parent → children's HandlerType cleared (parent.Kind != Message)
        var children = await readCtx.Set<Job>().Where(j => childIds.Contains(j.Id)).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        children.ShouldAllBe(j => j.HandlerType == null);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_DirectJob_ClearsHandlerTypeAndUpdatesCounters()
    {
        var ctx = _fixture.CreateContext();
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        for (var i = 0; i < ids.Length; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = ids[i],
                Kind = JobKind.Job,
                CurrentState = i < 2 ? State.Completed : State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                HandlerType = "Some.Handler",
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkRequeueJobs(ids);

        result.Succeeded.ShouldBe(4);

        var readCtx = _fixture.CreateContext();
        var jobs = await readCtx.Set<Job>().Where(j => ids.Contains(j.Id)).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        jobs.ShouldAllBe(j => j.CurrentState == State.Enqueued);
        jobs.ShouldAllBe(j => j.HandlerType == null);
        jobs.ShouldAllBe(j => j.ExpireAt == null);

        var counters = await readCtx.Set<Counter>().ToListAsync(Xunit.TestContext.Current.CancellationToken);
        AssertAppendOnly(counters);
        counters.Where(c => string.Equals(c.Key, "stats:succeeded", StringComparison.Ordinal)).Sum(c => c.Value).ShouldBe(0);
        counters.Where(c => string.Equals(c.Key, "stats:failed", StringComparison.Ordinal)).Sum(c => c.Value).ShouldBe(0);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_DuplicateIds_CountedAsSucceeded()
    {
        var ctx = _fixture.CreateContext();
        var id = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job { Id = id, Kind = JobKind.Job, CurrentState = State.Failed, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow, Queue = "default" });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkRequeueJobs([id, id, id]);

        result.Succeeded.ShouldBe(3);
        result.Skipped.ShouldBe(0);

        var readCtx = _fixture.CreateContext();
        var counters = await readCtx.Set<Counter>().ToListAsync(Xunit.TestContext.Current.CancellationToken);

        // Requeue does not rewrite stats:failed — the job did fail. The requeue counters it DOES write are
        // asserted in RequeueStatsTestsBase.
        AssertAppendOnly(counters);
        counters.Where(c => string.Equals(c.Key, "stats:failed", StringComparison.Ordinal)).Sum(c => c.Value).ShouldBe(0);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_AlreadyEnqueued_CountedAsSucceeded()
    {
        var ctx = _fixture.CreateContext();
        var id = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = id,
            Kind = JobKind.Job,
            CurrentState = State.Enqueued,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkRequeueJobs([id]);

        result.Succeeded.ShouldBe(1);
        result.Skipped.ShouldBe(0);
    }

    // Crash recovery stamps every job it requeues (#585); a bulk requeue clears the stamps of a chunk in that chunk's
    // one save, never with a write per row.
    [TimedFact]
    public async Task BulkRequeueJobs_TwoRecoveredJobs_ClearsBothStampsInTheChunksOneSave()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        await using (var seed = _fixture.CreateContext())
        {
            foreach (var id in ids)
            {
                var job = Job(id, JobKind.Job, State.Failed, parent: null);
                job.Metadata = RecoveryStamp.Stamp(null, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(15));
                seed.Set<Job>().Add(job);
            }

            await seed.SaveChangesAsync(ct);
        }

        var writes = new MetadataWrites();
        await using var context = CreateContextWith([writes]);
        writes.Column = context.Model.FindEntityType(typeof(Job))!.FindProperty(nameof(Warp.Core.Entities.Job.Metadata))!.GetColumnName();
        var svc = TestTasks.CreateJobCommandService(context);

        var result = await svc.BulkRequeueJobs(ids);

        result.Succeeded.ShouldBe(2);
        writes.Saves.ShouldBe(1);
        writes.JobsModifiedInSaves.ShouldBe(2);
        writes.MetadataUpdatesOutsideASave.ShouldBe(0);
        var stored = await _fixture.CreateContext().Set<Job>().AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => x.Metadata).ToListAsync(ct);
        stored.Count.ShouldBe(2);
        stored.ShouldAllBe(x => x == null || !x.Contains(RecoveryStamp.RecoveredAtKey));
    }

    [TimedFact]
    public async Task BulkRequeueJobs_LargeBatch_RequeuesAll()
    {
        var ctx = _fixture.CreateContext();
        var ids = Enumerable.Range(0, 1200).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            ctx.Set<Job>().Add(new Job { Id = id, Kind = JobKind.Job, CurrentState = State.Failed, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow, Queue = "default" });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkRequeueJobs(ids);

        result.Succeeded.ShouldBe(1200);

        var readCtx = _fixture.CreateContext();
        var stillFailed = await readCtx.Set<Job>()
            .Where(j => ids.Contains(j.Id))
            .Where(j => j.CurrentState != State.Enqueued)
            .CountAsync(Xunit.TestContext.Current.CancellationToken);
        stillFailed.ShouldBe(0);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_TwoConcurrentBulks_DoNotDeadlockAndConvergeJobCount()
    {
        // Two BulkRequeueJobs callers race for the same parent's children. With sorted parent
        // locks in Phase 2 plus sorted ids in Phase 1 UPDATEs, neither caller can hold parent
        // locks in opposing orders — no cross-caller deadlock cycle is possible. Final
        // parent.JobCount must equal the number of children actually transitioned Failed→Enqueued
        // (each row transitions at most once across the two callers via the conditional WHERE).
        var ctx = _fixture.CreateContext();
        var parentA = Guid.NewGuid();
        var parentB = Guid.NewGuid();
        var childIdsA = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        var childIdsB = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();

        ctx.Set<Job>().Add(new Job { Id = parentA, Kind = JobKind.Batch, CurrentState = State.Completed, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow, Queue = "default", JobCount = 0 });
        ctx.Set<Job>().Add(new Job { Id = parentB, Kind = JobKind.Batch, CurrentState = State.Completed, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow, Queue = "default", JobCount = 0 });
        foreach (var id in childIdsA)
        {
            ctx.Set<Job>().Add(new Job { Id = id, Kind = JobKind.Job, CurrentState = State.Failed, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow, Queue = "default", ParentJobId = parentA });
        }

        foreach (var id in childIdsB)
        {
            ctx.Set<Job>().Add(new Job { Id = id, Kind = JobKind.Job, CurrentState = State.Failed, CreateTime = DateTime.UtcNow, ScheduleTime = DateTime.UtcNow, Queue = "default", ParentJobId = parentB });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Caller 1 sees parents in {A, B} order; Caller 2 sees them in {B, A} order. Without
        // sorting at Phase 2, this would be the canonical opposing-lock-order deadlock setup.
        var caller1Ids = childIdsA.Concat(childIdsB).ToArray();
        var caller2Ids = childIdsB.Concat(childIdsA).ToArray();

        // On the context the dashboard really uses: Warp's own (rule 2.14), whose model makes the run id a
        // concurrency token, so every tracked parent save carries the run-id predicate here.
        await using var host = AddWarpOnlyTestHost.Build(_fixture);

        var task1 = Task.Run(() => InScopeAsync(host, x => x.BulkRequeueJobs(caller1Ids)));
        var task2 = Task.Run(() => InScopeAsync(host, x => x.BulkRequeueJobs(caller2Ids)));

        await Task.WhenAll(task1, task2);

        var readCtx = _fixture.CreateContext();
        var pA = await readCtx.Set<Job>().FirstAsync(j => j.Id == parentA, Xunit.TestContext.Current.CancellationToken);
        var pB = await readCtx.Set<Job>().FirstAsync(j => j.Id == parentB, Xunit.TestContext.Current.CancellationToken);

        // Each Failed→Enqueued transition bumps exactly one parent. Both callers race on the
        // same children but the conditional UPDATE ensures only one wins per row.
        pA.JobCount.ShouldBe(childIdsA.Length);
        pB.JobCount.ShouldBe(childIdsB.Length);

        var allChildren = await readCtx.Set<Job>().Where(j => caller1Ids.Contains(j.Id)).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        allChildren.ShouldAllBe(j => j.CurrentState == State.Enqueued);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_ConcurrentDelete_NeverCorruptsParentJobCount()
    {
        // Concurrent BulkRequeue + single Delete on the same Failed children: the conditional
        // UPDATE + parent lock combination guarantees parent.JobCount equals exactly the count
        // of children that ended up Enqueued, never over-bumped by raced-out children.
        var ctx = _fixture.CreateContext();
        var parentId = Guid.NewGuid();
        var childIds = Enumerable.Range(0, 30).Select(_ => Guid.NewGuid()).ToArray();

        ctx.Set<Job>().Add(new Job
        {
            Id = parentId,
            Kind = JobKind.Batch,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            JobCount = 0,
        });
        foreach (var id in childIds)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = id,
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                ParentJobId = parentId,
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // On the context the dashboard really uses: Warp's own (rule 2.14), the run id a concurrency token on it.
        await using var host = AddWarpOnlyTestHost.Build(_fixture);

        var requeueTask = InScopeAsync(host, x => x.BulkRequeueJobs(childIds));
        var deleteTasks = childIds.Select(id => Task.Run(async () =>
        {
            // A scope (a lease of the context) per task — DbContext is not thread-safe.
            // No catch: a delete that loses the race is a no-op, it does not throw.
            await InScopeAsync(host, x => x.DeleteJob(id));
        }));

        await Task.WhenAll([requeueTask, .. deleteTasks]);

        var readCtx = _fixture.CreateContext();
        var children = await readCtx.Set<Job>().Where(j => childIds.Contains(j.Id)).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        children.ShouldAllBe(j => j.CurrentState == State.Deleted || j.CurrentState == State.Enqueued);

        // Invariant: parent.JobCount bumps exactly once per successful Failed→Enqueued transition.
        // - Lower bound: any child currently Enqueued was requeued and survived (no later delete).
        //   So JobCount >= count(Enqueued).
        // - Upper bound: at most snapshot.Count children could have been requeued; some of those
        //   may have been deleted-after-requeue, which doesn't decrement parent.JobCount (a
        //   pre-existing semantic shared with single DeleteJob). So JobCount <= snapshot.Count.
        // The point of the test: bulk requeue never over-bumps from raced-out children whose
        // conditional UPDATE didn't actually fire.
        var actuallyEnqueued = children.Count(j => j.CurrentState == State.Enqueued);
        var parent = await readCtx.Set<Job>().FirstAsync(j => j.Id == parentId, Xunit.TestContext.Current.CancellationToken);
        parent.JobCount.ShouldBeGreaterThanOrEqualTo(actuallyEnqueued);
        parent.JobCount.ShouldBeLessThanOrEqualTo(childIds.Length);
    }

    [TimedFact]
    public async Task CancelBatch_CancelsNonTerminalChildren_LeavesTerminalUntouched()
    {
        // #238: cancelling a batch deletes/cancels every child that hasn't finished; terminal children
        // (Completed/Failed) are left as-is, and a Processing child is signalled for graceful cancellation.
        var batchId = Guid.NewGuid();
        var enqueued = Guid.NewGuid();
        var scheduled = Guid.NewGuid();
        var processing = Guid.NewGuid();
        var completed = Guid.NewGuid();
        var failed = Guid.NewGuid();

        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(Job(batchId, JobKind.Batch, State.Processing, parent: null));
        ctx.Set<Job>().Add(Job(enqueued, JobKind.Job, State.Enqueued, parent: batchId));
        ctx.Set<Job>().Add(Job(scheduled, JobKind.Job, State.Scheduled, parent: batchId));
        ctx.Set<Job>().Add(Job(processing, JobKind.Job, State.Processing, parent: batchId));
        ctx.Set<Job>().Add(Job(completed, JobKind.Job, State.Completed, parent: batchId));
        ctx.Set<Job>().Add(Job(failed, JobKind.Job, State.Failed, parent: batchId));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.CancelBatch(batchId);

        var readCtx = _fixture.CreateContext();
        var jobs = await readCtx.Set<Job>()
            .Where(x => x.ParentJobId == batchId)
            .ToDictionaryAsync(x => x.Id, Xunit.TestContext.Current.CancellationToken);

        jobs[enqueued].CurrentState.ShouldBe(State.Deleted);
        jobs[scheduled].CurrentState.ShouldBe(State.Deleted);
        jobs[processing].CurrentState.ShouldBe(State.Processing);
        jobs[processing].CancellationMode.ShouldBe(CancellationMode.Graceful);
        jobs[completed].CurrentState.ShouldBe(State.Completed);
        jobs[failed].CurrentState.ShouldBe(State.Failed);

        // Three non-terminal children were acted on (2 deleted + 1 graceful).
        result.Succeeded.ShouldBe(3);
    }

    [TimedFact]
    public async Task CancelBatch_JobIsNotABatch_Throws()
    {
        var jobId = Guid.NewGuid();
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(Job(jobId, JobKind.Job, State.Enqueued, parent: null));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());

        await Should.ThrowAsync<ArgumentException>(() => svc.CancelBatch(jobId));
    }

    [TimedFact]
    public async Task CancelBatch_BatchNotFound_Throws()
    {
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());

        await Should.ThrowAsync<ArgumentException>(() => svc.CancelBatch(Guid.NewGuid()));
    }

    [TimedFact]
    public async Task CancelBatch_CancelsNonTerminalDescendants_Transitively()
    {
        // #238 review fix: cancellation must reach descendants, not just direct children — a pending
        // continuation hanging off an already-completed batch child would otherwise still run.
        var batchId = Guid.NewGuid();
        var childCompleted = Guid.NewGuid();
        var childProcessing = Guid.NewGuid();
        var pendingContinuation = Guid.NewGuid(); // Scheduled, parent = childCompleted (terminal)
        var grandOfProcessing = Guid.NewGuid();   // Enqueued, parent = childProcessing
        var terminalGrandchild = Guid.NewGuid();  // Completed, parent = childCompleted

        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(Job(batchId, JobKind.Batch, State.Processing, parent: null));
        ctx.Set<Job>().Add(Job(childCompleted, JobKind.Job, State.Completed, parent: batchId));
        ctx.Set<Job>().Add(Job(childProcessing, JobKind.Job, State.Processing, parent: batchId));
        ctx.Set<Job>().Add(Job(pendingContinuation, JobKind.Job, State.Scheduled, parent: childCompleted));
        ctx.Set<Job>().Add(Job(grandOfProcessing, JobKind.Job, State.Enqueued, parent: childProcessing));
        ctx.Set<Job>().Add(Job(terminalGrandchild, JobKind.Job, State.Completed, parent: childCompleted));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.CancelBatch(batchId);

        var readCtx = _fixture.CreateContext();
        var jobs = await readCtx.Set<Job>()
            .Where(x => x.Id != batchId)
            .ToDictionaryAsync(x => x.Id, Xunit.TestContext.Current.CancellationToken);

        // Non-terminal descendants cancelled, including one under a terminal child.
        jobs[pendingContinuation].CurrentState.ShouldBe(State.Deleted);
        jobs[grandOfProcessing].CurrentState.ShouldBe(State.Deleted);
        jobs[childProcessing].CurrentState.ShouldBe(State.Processing);
        jobs[childProcessing].CancellationMode.ShouldBe(CancellationMode.Graceful);

        // Terminal jobs left untouched.
        jobs[childCompleted].CurrentState.ShouldBe(State.Completed);
        jobs[terminalGrandchild].CurrentState.ShouldBe(State.Completed);
    }

    // Two children of one batch, in two chunks of one call (500 ids each, the rest missing). Another caller adds to the batch's JobCount right after the first chunk committed: the second chunk
    // counts on top of that, not on top of the batch the first chunk left tracked.
    [TimedFact]
    public async Task BulkRequeueJobs_ParentChangedBetweenTwoChunks_KeepsTheOtherCallersCount()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var (parentId, childIds) = await SeedBatchWithTwoFailedChildrenAsync();
        var missing = Enumerable.Range(0, 499).Select(_ => Guid.NewGuid());
        var otherCaller = new AfterTheFirstCommit(() => AddToJobCountAsync(parentId, 5));
        await using var context = CreateContextWith([otherCaller]);

        var result = await TestTasks.CreateJobCommandService(context).BulkRequeueJobs([childIds[0], .. missing, childIds[1]]);

        result.Succeeded.ShouldBe(2);
        otherCaller.Commits.ShouldBe(2);
        var parent = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(x => x.Id == parentId, ct);
        parent.JobCount.ShouldBe(7);
        parent.CurrentState.ShouldBe(State.Awaiting);
    }

    // The same across two calls in one scope, on Warp's own context. The batch also completed in between, so the second
    // call has to see that and reopen it.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requeue_ParentChangedBetweenTwoCallsInOneScope_KeepsTheOtherCallersChange(bool bulk)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var (parentId, childIds) = await SeedBatchWithTwoFailedChildrenAsync();
        await using var host = AddWarpOnlyTestHost.Build(_fixture);

        await InScopeAsync(host, async x =>
        {
            await (bulk ? x.BulkRequeueJobs([childIds[0]]) : x.RequeueJob(childIds[0]));
            await AddToJobCountAsync(parentId, 5);
            await _fixture.CreateContext().Set<Job>()
                .Where(y => y.Id == parentId)
                .ExecuteUpdateAsync(y => y.SetProperty(z => z.CurrentState, State.Completed), ct);
            await (bulk ? x.BulkRequeueJobs([childIds[1]]) : x.RequeueJob(childIds[1]));
        });

        var parent = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(x => x.Id == parentId, ct);
        parent.JobCount.ShouldBe(7);
        parent.CurrentState.ShouldBe(State.Awaiting);
    }

    // The job itself is read fresh under its lock too: it started after the scope first read it, so it is cancelled.
    [TimedFact]
    public async Task CancelJob_JobStartedSinceTheScopeFirstReadIt_RequestsCancellation()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = Guid.NewGuid();
        await using var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(Job(jobId, JobKind.Job, State.Enqueued, parent: null));
        await ctx.SaveChangesAsync(ct);
        await using var host = AddWarpOnlyTestHost.Build(_fixture);

        await InScopeAsync(host, async x =>
        {
            await x.CancelJob(jobId);
            await _fixture.CreateContext().Set<Job>()
                .Where(y => y.Id == jobId)
                .ExecuteUpdateAsync(y => y.SetProperty(z => z.CurrentState, State.Processing), ct);
            await x.CancelJob(jobId);
        });

        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, ct);
        job.CancellationMode.ShouldBe(CancellationMode.GracefulFail);
    }

    // A cancel of a completed message does nothing but read it; another scope then requeues its child, which sets the
    // message running again. The delete sees that under the lock and leaves the running message to the Orchestrator.
    [TimedFact]
    public async Task DeleteJob_MessageRunningAgainSinceTheScopeFirstReadIt_LeavesItRunning()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var messageId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        await using var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(
            Job(messageId, JobKind.Message, State.Completed, parent: null),
            Job(childId, JobKind.Job, State.Failed, messageId));
        await ctx.SaveChangesAsync(ct);
        await using var host = AddWarpOnlyTestHost.Build(_fixture);

        await InScopeAsync(host, async x =>
        {
            await x.CancelJob(messageId);
            await InScopeAsync(host, y => y.RequeueJob(childId));
            await x.DeleteJob(messageId);
        });

        var readCtx = _fixture.CreateContext();
        var message = await readCtx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == messageId, ct);
        message.CurrentState.ShouldBe(State.Processing);
        (await readCtx.Set<JobLog>().AsNoTracking().CountAsync(x => x.JobId == messageId, ct)).ShouldBe(0);
    }

    // The database can also end a deadlock once the chunk has updated its rows and staged its logs and counters: in
    // the save, which leaves them all pending, or at the commit, after they were saved. The retry starts clean.
    [TimedTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BulkCall_RolledBackAfterStagingItsChanges_WritesEachOnce(bool requeue, bool atCommit)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var (parentId, childIds) = await SeedBatchWithTwoFailedChildrenAsync();
        var deadlock = new DeadlockOnce(atCommit);
        await using var context = CreateContextWith([deadlock.Save, deadlock.Commit]);

        // Built as AddWarp builds it on its own lease: with the classifier, which turns the retry on.
        var svc = new JobCommandService<TestContext>(
            context,
            TimeProvider.System,
            Options.Create(new WarpConfiguration()),
            TestTasks.NullTransport,
            TestTasks.QueriesFor(context),
            new ServerTaskSignals<TestContext>(),
            deadlock);

        var result = await (requeue ? svc.BulkRequeueJobs(childIds) : svc.BulkDeleteJobs(childIds));

        deadlock.Thrown.ShouldBeTrue();
        result.Succeeded.ShouldBe(2);
        result.Skipped.ShouldBe(0);
        var (state, statKey) = requeue ? (State.Enqueued, "stats:requeued") : (State.Deleted, "stats:deleted");
        var readCtx = _fixture.CreateContext();
        var jobs = await readCtx.Set<Job>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        childIds.ShouldAllBe(x => jobs[x].CurrentState == state);
        jobs[parentId].JobCount.ShouldBe(requeue ? 2 : 0);
        var logged = await readCtx.Set<JobLog>().AsNoTracking().Select(x => x.JobId).ToListAsync(ct);
        logged.ShouldBe(childIds, ignoreOrder: true);
        (await readCtx.Set<Counter>().AsNoTracking().Where(x => x.Key == statKey).SumAsync(x => (long)x.Value, ct)).ShouldBe(2);
    }

    /// <summary>
    /// The append-only rule (RSC4) is "no negative <see cref="Counter"/> row is ever written". That is
    /// strictly stronger than a key summing to 0, which a compensating <c>+1 / -1</c> pair also satisfies —
    /// and that pair is exactly the decrement this work removed, so the sum alone would not pin it out.
    /// </summary>
    private static void AssertAppendOnly(List<Counter> counters) =>
        counters.ShouldNotContain(c => c.Value < 0, "stats: counters are append-only — no row may be negative.");

    private static Job Job(Guid id, JobKind kind, State state, Guid? parent) =>
        new()
        {
            Id = id,
            Kind = kind,
            CurrentState = state,
            ParentJobId = parent,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        };

    private TestContext CreateContextWith(IInterceptor[] interceptors)
    {
        using var baseContext = _fixture.CreateContext();
        var options = new DbContextOptionsBuilder<TestContext>((DbContextOptions<TestContext>)baseContext.GetService<IDbContextOptions>())
            .AddInterceptors(interceptors)
            .Options;

        return new TestContext(options);
    }

    private async Task<(Guid ParentId, Guid[] ChildIds)> SeedBatchWithTwoFailedChildrenAsync()
    {
        var parentId = Guid.NewGuid();
        Guid[] childIds = [Guid.NewGuid(), Guid.NewGuid()];
        await using var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(Job(parentId, JobKind.Batch, State.Completed, parent: null));
        ctx.Set<Job>().AddRange(childIds.Select(x => Job(x, JobKind.Job, State.Failed, parentId)));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        return (parentId, childIds);
    }

    private async Task AddToJobCountAsync(Guid jobId, int count)
    {
        await using var ctx = _fixture.CreateContext();
        await ctx.Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.JobCount, y => y.JobCount + count), Xunit.TestContext.Current.CancellationToken);
    }

    // The dashboard's job command service in a scope of its own, on a lease of Warp's context.
    private static async Task InScopeAsync(AddWarpOnlyTestHost host, Func<IJobCommandService, Task> act)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<IJobCommandService>());
    }

    private static async Task<T> InScopeAsync<T>(AddWarpOnlyTestHost host, Func<IJobCommandService, Task<T>> act)
    {
        await using var scope = host.Services.CreateAsyncScope();

        return await act(scope.ServiceProvider.GetRequiredService<IJobCommandService>());
    }

    private sealed class AfterTheFirstCommit(Func<Task> act) : DbTransactionInterceptor
    {
        public int Commits { get; private set; }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (++Commits == 1)
            {
                await act();
            }
        }
    }

    // Counts the saves of a call, the jobs each changes, and the UPDATEs that set a job's metadata outside a save.
    private sealed class MetadataWrites : DbCommandInterceptor, ISaveChangesInterceptor
    {
        private bool _inSave;

        public string Column { get; set; } = string.Empty;

        public int Saves { get; private set; }

        public int JobsModifiedInSaves { get; private set; }

        public int MetadataUpdatesOutsideASave { get; private set; }

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Saves++;
            JobsModifiedInSaves += eventData.Context!.ChangeTracker.Entries<Job>().Count(x => x.State == EntityState.Modified);
            _inSave = true;

            return ValueTask.FromResult(result);
        }

        public ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            _inSave = false;

            return ValueTask.FromResult(result);
        }

        public Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            _inSave = false;

            return Task.CompletedTask;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);

            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command)
        {
            var setsMetadata = Regex.IsMatch(
                command.CommandText,
                $@"\bUPDATE\b[\s\S]*\bSET\b[\s\S]*\b{Regex.Escape(Column)}\b",
                RegexOptions.IgnoreCase,
                TimeSpan.FromSeconds(1));
            if (setsMetadata && !_inSave)
            {
                MetadataUpdatesOutsideASave++;
            }
        }
    }

    // Fails the first save, or the first commit, with an error that it classifies as a deadlock itself.
    private sealed class DeadlockOnce : IDatabaseExceptionClassifier
    {
        private readonly InvalidOperationException _deadlock = new("deadlock");

        public DeadlockOnce(bool atCommit)
        {
            Save = new SaveInterceptor(() => ThrowOnce(!atCommit));
            Commit = new CommitInterceptor(() => ThrowOnce(atCommit));
        }

        public IInterceptor Save { get; }

        public IInterceptor Commit { get; }

        public bool Thrown { get; private set; }

        public bool IsUniqueConstraintViolation(DbUpdateException ex) => false;

        public bool IsTransientDeadlock(Exception ex) => ReferenceEquals(ex, _deadlock);

        private void ThrowOnce(bool here)
        {
            if (here && !Thrown)
            {
                Thrown = true;

                throw _deadlock;
            }
        }

        private sealed class SaveInterceptor(Action act) : SaveChangesInterceptor
        {
            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                act();

                return ValueTask.FromResult(result);
            }
        }

        private sealed class CommitInterceptor(Action act) : DbTransactionInterceptor
        {
            public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            {
                act();

                return ValueTask.FromResult(result);
            }
        }
    }

    private async Task<(Guid ParentId, Guid ChildId)> SeedContinuationOfACompletedJobAsync()
    {
        var ctx = _fixture.CreateContext();
        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = parentId,
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ExpireAt = DateTime.UtcNow.AddDays(1),
        });
        ctx.Set<Job>().Add(new Job
        {
            Id = childId,
            Kind = JobKind.Job,
            Type = "ContinuationType",
            CurrentState = State.Failed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ParentJobId = parentId,
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        return (parentId, childId);
    }

    private async Task AssertParentStillCompletedAsync(Guid parentId, Guid childId)
    {
        var readCtx = _fixture.CreateContext();
        var parent = await readCtx.Set<Job>().FirstAsync(x => x.Id == parentId, Xunit.TestContext.Current.CancellationToken);
        parent.CurrentState.ShouldBe(State.Completed);
        parent.ExpireAt.ShouldNotBeNull();
        var child = await readCtx.Set<Job>().FirstAsync(x => x.Id == childId, Xunit.TestContext.Current.CancellationToken);
        child.CurrentState.ShouldBe(State.Enqueued);
    }
}
