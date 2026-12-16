using System.Data.Common;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Features.Cancellation;

[GenerateDatabaseTests]
public abstract class CancellationModeTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected CancellationModeTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task DeleteJob_WhenProcessing_SetsCancellationModeGraceful()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            Kind = JobKind.Job,
            CurrentState = State.Processing,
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
        job.CurrentState.ShouldBe(State.Processing);
        job.CancellationMode.ShouldBe(CancellationMode.Graceful);
        job.ExpireAt.ShouldBeNull();

        var logs = await readCtx.Set<JobLog>().Where(l => l.JobId == jobId).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        logs.ShouldContain(l => l.EventType == "CancellationRequested");
    }

    // Cancel (#477) is a request of its own on a running job: the worker ends it Failed, not Deleted, so the
    // row carries a different mode. Like DeleteJob on a running job, it changes nothing else on the row.
    [TimedFact]
    public async Task CancelJob_WhenProcessing_SetsCancellationModeGracefulFail()
    {
        // Arrange
        var jobId = await InsertJobAsync(State.Processing);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.CancelJob(jobId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstAsync(x => x.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.CurrentState.ShouldBe(State.Processing);
        job.CancellationMode.ShouldBe(CancellationMode.GracefulFail);
        job.ExpireAt.ShouldBeNull();

        var logs = await readCtx.Set<JobLog>().Where(x => x.JobId == jobId).ToListAsync(Xunit.TestContext.Current.CancellationToken);
        var requested = logs.ShouldHaveSingleItem();
        requested.EventType.ShouldBe("CancellationRequested");
        requested.Message.ShouldContain("marked failed");
    }

    // Only a running job has a handler to stop. A job that is not running is left exactly as it is: failing
    // one that never ran would count a failure that did not happen, and removing it is what Delete is for.
    [TimedTheory]
    [InlineData(State.Enqueued)]
    [InlineData(State.Scheduled)]
    [InlineData(State.Completed)]
    [InlineData(State.Failed)]
    [InlineData(State.Deleted)]
    public async Task CancelJob_WhenNotProcessing_LeavesTheJobAsItIs(State state)
    {
        // Arrange
        var jobId = await InsertJobAsync(state);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.CancelJob(jobId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstAsync(x => x.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.CurrentState.ShouldBe(state);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        (await readCtx.Set<JobLog>().CountAsync(x => x.JobId == jobId, Xunit.TestContext.Current.CancellationToken)).ShouldBe(0);
        (await readCtx.Set<Counter>().CountAsync(Xunit.TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    // A pending delete is the stronger request and stays; a pending cancel is not asked for twice.
    [TimedTheory]
    [InlineData(CancellationMode.Graceful)]
    [InlineData(CancellationMode.GracefulFail)]
    public async Task CancelJob_WhenACancellationIsAlreadyPending_ChangesNothing(CancellationMode pending)
    {
        // Arrange
        var jobId = await InsertJobAsync(State.Processing, pending);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.CancelJob(jobId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstAsync(x => x.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.CancellationMode.ShouldBe(pending);
        (await readCtx.Set<JobLog>().CountAsync(x => x.JobId == jobId, Xunit.TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    [TimedFact]
    public async Task CancelJob_WhenTheJobDoesNotExist_Throws()
    {
        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var exception = await Should.ThrowAsync<ArgumentException>(() => svc.CancelJob(Guid.NewGuid()));

        // Assert
        exception.ParamName.ShouldBe("jobId");
    }

    // A running message or batch has no handler of its own: no worker watches it, so a mark on it was never read,
    // and the Orchestrator ends it from its children. Cancel leaves it as it is, as it does any job it cannot stop.
    [TimedTheory]
    [InlineData(JobKind.Message)]
    [InlineData(JobKind.Batch)]
    public async Task CancelJob_WhenARunningMessageOrBatch_LeavesItAsItIs(JobKind kind)
    {
        // Arrange
        var jobId = await InsertJobAsync(State.Processing, kind: kind);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.CancelJob(jobId);

        // Assert
        await AssertUntouchedAsync(jobId);
    }

    // Like Cancel, and like Requeue on a running job: a running parent is the Orchestrator's to end. A batch is
    // stopped through CancelBatch, which deletes its unfinished descendants.
    [TimedTheory]
    [InlineData(JobKind.Message)]
    [InlineData(JobKind.Batch)]
    public async Task DeleteJob_WhenARunningMessageOrBatch_LeavesItAsItIs(JobKind kind)
    {
        // Arrange
        var jobId = await InsertJobAsync(State.Processing, kind: kind);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.DeleteJob(jobId);

        // Assert
        await AssertUntouchedAsync(jobId);
    }

    // The bulk delete agrees with the single one: the running job beside it is marked, the running parent skipped.
    [TimedTheory]
    [InlineData(JobKind.Message)]
    [InlineData(JobKind.Batch)]
    public async Task BulkDeleteJobs_WhenARunningMessageOrBatch_SkipsIt(JobKind kind)
    {
        // Arrange
        var parentId = await InsertJobAsync(State.Processing, kind: kind);
        var jobId = await InsertJobAsync(State.Processing);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkDeleteJobs([parentId, jobId]);

        // Assert
        result.Succeeded.ShouldBe(1);
        result.Skipped.ShouldBe(1);
        await AssertUntouchedAsync(parentId);
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstAsync(x => x.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.CancellationMode.ShouldBe(CancellationMode.Graceful);
    }

    // An id passed twice counts twice, each time as that id's outcome: a skipped one (a running parent, a missing
    // job) as skipped, one deleted now or before as succeeded. The totals still add up to what was passed.
    [TimedFact]
    public async Task BulkDeleteJobs_WithDuplicateIds_CountsEachAsItsIdsOutcome()
    {
        // Arrange
        var parentId = await InsertJobAsync(State.Processing, kind: JobKind.Message);
        var missingId = Guid.NewGuid();
        var deletableId = await InsertJobAsync(State.Failed);
        var deletedId = await InsertJobAsync(State.Deleted);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.BulkDeleteJobs([parentId, parentId, missingId, missingId, deletableId, deletableId, deletedId, deletedId]);

        // Assert
        result.Skipped.ShouldBe(4);
        result.Succeeded.ShouldBe(4);
        var readCtx = _fixture.CreateContext();
        var parent = await readCtx.Set<Job>().FirstAsync(x => x.Id == parentId, Xunit.TestContext.Current.CancellationToken);
        parent.CancellationMode.ShouldBe(CancellationMode.None);
        (await readCtx.Set<Job>().FirstAsync(x => x.Id == deletableId, Xunit.TestContext.Current.CancellationToken)).CurrentState.ShouldBe(State.Deleted);
    }

    // CancelBatch goes through the bulk delete, so a running nested batch is skipped like any running parent; its
    // own unfinished descendants are still reached and cancelled, and it ends when they do.
    [TimedFact]
    public async Task CancelBatch_WithARunningNestedBatch_SkipsItAndCancelsItsDescendants()
    {
        // Arrange
        var batchId = await InsertJobAsync(State.Processing, kind: JobKind.Batch);
        var childId = await InsertJobAsync(State.Enqueued, parent: batchId);
        var nestedId = await InsertJobAsync(State.Processing, kind: JobKind.Batch, parent: batchId);
        var nestedRunningId = await InsertJobAsync(State.Processing, parent: nestedId);
        var nestedWaitingId = await InsertJobAsync(State.Enqueued, parent: nestedId);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.CancelBatch(batchId);

        // Assert
        result.Succeeded.ShouldBe(3);
        result.Skipped.ShouldBe(1);
        var readCtx = _fixture.CreateContext();
        var jobs = await readCtx.Set<Job>()
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Id, Xunit.TestContext.Current.CancellationToken);
        jobs[nestedId].CurrentState.ShouldBe(State.Processing);
        jobs[nestedId].CancellationMode.ShouldBe(CancellationMode.None);
        jobs[nestedRunningId].CurrentState.ShouldBe(State.Processing);
        jobs[nestedRunningId].CancellationMode.ShouldBe(CancellationMode.Graceful);
        jobs[nestedWaitingId].CurrentState.ShouldBe(State.Deleted);
        jobs[childId].CurrentState.ShouldBe(State.Deleted);
        jobs[batchId].CancellationMode.ShouldBe(CancellationMode.None);
    }

    // Another caller deletes one of the jobs while this bulk delete runs, just before its update. The bulk delete
    // locks its rows and reads them again under the lock, so the other caller cannot get in between: the rows it read are the rows
    // it deletes, each counted, logged and announced once. Read without a lock, the job the other caller deleted was
    // counted, logged and announced as this call's too.
    [TimedFact]
    public async Task BulkDeleteJobs_AnotherCallerDeletesAJobBeforeTheUpdate_CountsAndLogsOnlyWhatThisCallDeleted()
    {
        SqliteSkip.When(_fixture, "The bulk delete holds SQLite's one write lock for its whole transaction, so no other delete can run inside it.");

        // Arrange
        var raceId = await InsertJobAsync(State.Failed);
        var otherId = await InsertJobAsync(State.Failed);
        var competitor = new DeleteBeforeTheFirstUpdate(_fixture, raceId);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(CreateContextWith(competitor));
        var result = await svc.BulkDeleteJobs([raceId, otherId]);

        // Assert
        competitor.Tried.ShouldBeTrue("the other caller never ran");
        var readCtx = _fixture.CreateContext();
        var deletedLogs = await readCtx.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.EventType == "Deleted")
            .GroupBy(x => x.JobId)
            .Select(x => new { JobId = x.Key, Count = x.Count() })
            .ToDictionaryAsync(x => x.JobId, x => x.Count, Xunit.TestContext.Current.CancellationToken);
        deletedLogs[raceId].ShouldBe(1);
        deletedLogs[otherId].ShouldBe(1);
        var deletedCounted = await readCtx.Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key == "stats:deleted")
            .SumAsync(x => (long)x.Value, Xunit.TestContext.Current.CancellationToken);

        // What this call counted as deleted is what it deleted: both jobs when it held them, one when the other
        // caller got there first.
        var ours = competitor.Deleted ? 1 : 2;
        result.Succeeded.ShouldBe(ours);
        result.Skipped.ShouldBe(2 - ours);
        deletedCounted.ShouldBe(ours);
        competitor.Deleted.ShouldBeFalse("the rows are locked before they are read");
    }

    // The bulk delete locks only the jobs it can change: not a parent it leaves as it is (already Deleted, or a
    // running message or batch). RequeueJob locks a child before its parent, so a bulk delete that locked such a
    // parent ahead of its child, in id order, could deadlock with it.
    [TimedFact]
    public async Task BulkDeleteJobs_WithParentsItLeavesAsTheyAre_LocksOnlyTheJobsItChanges()
    {
        // Arrange
        var deletedParentId = await InsertJobAsync(State.Deleted, kind: JobKind.Batch);
        var runningParentId = await InsertJobAsync(State.Processing, kind: JobKind.Message);
        var firstChildId = await InsertJobAsync(State.Failed, parent: deletedParentId);
        var secondChildId = await InsertJobAsync(State.Failed, parent: runningParentId);
        var context = _fixture.CreateContext();
        var queries = LockedIds.Wrap(Warp.Tests.Helpers.TestTasks.QueriesFor(context));
        var svc = new JobCommandService<TestContext>(
            context,
            TimeProvider.System,
            Options.Create(new WarpConfiguration()),
            Warp.Tests.Helpers.TestTasks.NullTransport,
            queries,
            new ServerTaskSignals<TestContext>());

        // Act
        var result = await svc.BulkDeleteJobs([deletedParentId, runningParentId, firstChildId, secondChildId]);

        // Assert
        ((LockedIds)(object)queries).Locked.ShouldBe([firstChildId, secondChildId], ignoreOrder: true);
        result.Succeeded.ShouldBe(3);
        result.Skipped.ShouldBe(1);
    }

    // A job the bulk delete read as Failed is requeued by another caller before the bulk delete locks it. The caller
    // asked to delete the job it saw, not the work it has become: the job is skipped and stays Enqueued, as the
    // conditional UPDATE on the state it was read in skipped it before.
    [TimedFact]
    public async Task BulkDeleteJobs_AJobRequeuedBetweenTheReadAndTheLock_IsSkipped()
    {
        // Arrange
        var requeuedId = await InsertJobAsync(State.Failed);
        var otherId = await InsertJobAsync(State.Failed);
        var requeue = new RequeueBeforeTheTransaction(_fixture, requeuedId);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(CreateContextWith(requeue));
        var result = await svc.BulkDeleteJobs([requeuedId, otherId]);

        // Assert
        requeue.Requeued.ShouldBeTrue("the other caller never requeued the job");
        result.Succeeded.ShouldBe(1);
        result.Skipped.ShouldBe(1);
        var readCtx = _fixture.CreateContext();
        var jobs = await readCtx.Set<Job>()
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Id, Xunit.TestContext.Current.CancellationToken);
        jobs[requeuedId].CurrentState.ShouldBe(State.Enqueued);
        jobs[otherId].CurrentState.ShouldBe(State.Deleted);
        (await readCtx.Set<JobLog>().AsNoTracking().CountAsync(x => x.JobId == requeuedId, Xunit.TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    // A bulk delete or bulk requeue changes a parent and its child, and locks them in id order: it holds the parent
    // and waits for the child, which another caller holds while it asks for the parent, as RequeueJob(child) does. The
    // database breaks the deadlock by rolling the bulk call back; it reads, locks and writes the chunk again once the
    // other caller committed, and counts, logs and announces each job once.
    [TimedTheory(30_000)] // genuinely slow: the database detects the deadlock (SQL Server's lock monitor runs every 5 s)
    [InlineData(false)]
    [InlineData(true)]
    public async Task BulkCall_RolledBackToBreakADeadlock_RetriesTheChunk(bool requeue)
    {
        SqliteSkip.When(_fixture, "SQLite has one writer at a time: two transactions never each hold a row the other waits for.");

        // Arrange: ids that sort the parent first in .NET, PostgreSQL and SQL Server alike.
        var parentId = await InsertJobAsync(State.Failed, kind: JobKind.Batch, id: Guid.Parse("11111111-1111-1111-1111-111111111111"));
        var childId = await InsertJobAsync(State.Failed, parent: parentId, id: Guid.Parse("22222222-2222-2222-2222-222222222222"));
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var other = _fixture.CreateContext();
        var queries = Warp.Tests.Helpers.TestTasks.QueriesFor(other);
        await using var transaction = await other.Database.BeginTransactionAsync(ct);

        // Make the bulk call the one the database rolls back.
        await other.Database.ExecuteSqlRawAsync(
            other.Database.IsNpgsql() ? "SET LOCAL deadlock_timeout = '20s'" : "SET DEADLOCK_PRIORITY HIGH",
            ct);
        (await queries.LockJobByIdWaitAsync(other, childId, ct)).ShouldNotBeNull();

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var bulk = requeue ? svc.BulkRequeueJobs([parentId, childId]) : svc.BulkDeleteJobs([parentId, childId]);
        await WarpTestServer.WaitUntil("the bulk call to wait for the child's lock", async () => bulk.IsCompleted || await IsWaitingOnALockAsync(), ct: ct);
        (await queries.LockJobByIdWaitAsync(other, parentId, ct)).ShouldNotBeNull();
        await transaction.CommitAsync(ct);
        var result = await bulk;

        // Assert
        result.Succeeded.ShouldBe(2);
        result.Skipped.ShouldBe(0);
        var (state, eventType, statKey) = requeue
            ? (State.Enqueued, "Requeued", "stats:requeued")
            : (State.Deleted, "Deleted", "stats:deleted");
        var readCtx = _fixture.CreateContext();
        (await readCtx.Set<Job>().AsNoTracking().CountAsync(x => x.CurrentState == state, ct)).ShouldBe(2);
        (await readCtx.Set<JobLog>().AsNoTracking().CountAsync(x => x.EventType == eventType, ct)).ShouldBe(2);
        (await readCtx.Set<Counter>().AsNoTracking().Where(x => x.Key == statKey).SumAsync(x => (long)x.Value, ct)).ShouldBe(2);
    }

    // As above, and the caller that wins the deadlock changes the child: it requeues the job the bulk delete saw
    // failed, or deletes the one the bulk requeue saw failed. The bulk call still skips it on its second attempt,
    // which works from the states it first read, and changes the parent.
    [TimedTheory(30_000)] // genuinely slow: the database detects the deadlock (SQL Server's lock monitor runs every 5 s)
    [InlineData(false)]
    [InlineData(true)]
    public async Task BulkCall_RetriedAfterADeadlock_SkipsTheJobTheOtherCallerChanged(bool requeue)
    {
        SqliteSkip.When(_fixture, "SQLite has one writer at a time: two transactions never each hold a row the other waits for.");

        // Arrange: ids that sort the parent first in .NET, PostgreSQL and SQL Server alike.
        var parentId = await InsertJobAsync(State.Awaiting, kind: JobKind.Batch, id: Guid.Parse("11111111-1111-1111-1111-111111111111"));
        var childId = await InsertJobAsync(State.Failed, parent: parentId, id: Guid.Parse("22222222-2222-2222-2222-222222222222"));
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var other = _fixture.CreateContext();
        var queries = Warp.Tests.Helpers.TestTasks.QueriesFor(other);
        await using var transaction = await other.Database.BeginTransactionAsync(ct);

        // Make the bulk call the one the database rolls back.
        await other.Database.ExecuteSqlRawAsync(
            other.Database.IsNpgsql() ? "SET LOCAL deadlock_timeout = '20s'" : "SET DEADLOCK_PRIORITY HIGH",
            ct);
        var child = await queries.LockJobByIdWaitAsync(other, childId, ct);
        child.ShouldNotBeNull();

        // Act
        var afterRollback = new HoldReadsAfterTheFirstTransaction();
        await using var context = CreateContextWith(afterRollback);
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(context);
        var bulk = requeue ? svc.BulkRequeueJobs([parentId, childId]) : svc.BulkDeleteJobs([parentId, childId]);
        await WarpTestServer.WaitUntil("the bulk call to wait for the child's lock", async () => bulk.IsCompleted || await IsWaitingOnALockAsync(), ct: ct);
        child.CurrentState = requeue ? State.Deleted : State.Enqueued;
        await other.SaveChangesAsync(ct);
        (await queries.LockJobByIdWaitAsync(other, parentId, ct)).ShouldNotBeNull();
        await transaction.CommitAsync(ct);
        afterRollback.Release();
        var result = await bulk;

        // Assert
        afterRollback.Transactions.ShouldBe(2);
        result.Succeeded.ShouldBe(1);
        result.Skipped.ShouldBe(1);
        var readCtx = _fixture.CreateContext();
        var states = await readCtx.Set<Job>().AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.CurrentState, ct);
        states[childId].ShouldBe(requeue ? State.Deleted : State.Enqueued);
        states[parentId].ShouldBe(requeue ? State.Enqueued : State.Deleted);
        (await readCtx.Set<JobLog>().AsNoTracking().CountAsync(x => x.JobId == childId, ct)).ShouldBe(0);
    }

    // The context can be the application's, with entities of its own tracked. A chunk rolled back at its commit, after
    // everything was saved, gives them back as they were: the unsaved one still Added, the tracked parent not yet
    // counted. The attempt that commits then saves the caller's entity with its own, once.
    [TimedFact]
    public async Task BulkRequeueJobs_ChunkRetried_KeepsWhatTheCallerTracks()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var parentId = await InsertJobAsync(State.Completed, kind: JobKind.Batch);
        var childId = await InsertJobAsync(State.Failed, parent: parentId);
        var failure = new FailTheFirstCommit();
        await using var context = CreateContextWith(failure);
        var parent = await context.Set<Job>().SingleAsync(x => x.Id == parentId, ct);
        var pending = new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Scheduled,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow.AddHours(1),
            Queue = "default",
        };
        context.Set<Job>().Add(pending);
        var atRetry = string.Empty;
        failure.OnSecondTransaction = () => atRetry = $"{context.Entry(pending).State}, {context.Entry(parent).State}, {parent.JobCount}";
        var svc = new JobCommandService<TestContext>(
            context,
            TimeProvider.System,
            Options.Create(new WarpConfiguration()),
            Warp.Tests.Helpers.TestTasks.NullTransport,
            Warp.Tests.Helpers.TestTasks.QueriesFor(context),
            new ServerTaskSignals<TestContext>(),
            failure);

        // Act
        var result = await svc.BulkRequeueJobs([childId]);

        // Assert
        atRetry.ShouldBe("Added, Unchanged, 0");
        result.Succeeded.ShouldBe(1);
        context.ChangeTracker.Entries().Select(x => x.Entity).ShouldBe([parent, pending], ignoreOrder: true);
        var readCtx = _fixture.CreateContext();
        (await readCtx.Set<Job>().AsNoTracking().CountAsync(x => x.Id == pending.Id, ct)).ShouldBe(1);
        (await readCtx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == parentId, ct)).JobCount.ShouldBe(1);
        (await readCtx.Set<JobLog>().AsNoTracking().CountAsync(x => x.JobId == childId, ct)).ShouldBe(1);
    }

    // A job passed to the bulk delete is committed by a publisher only after the bulk delete's lock statement, and
    // another caller deletes it before the bulk delete's update. The bulk delete locks only what it read before it
    // locked, so it skips the job as missing: it does not count, log or announce the other caller's delete.
    [TimedFact]
    public async Task BulkDeleteJobs_AJobCommittedAfterTheLockAndDeletedByAnotherCaller_IsSkipped()
    {
        SqliteSkip.When(_fixture, "The bulk delete holds SQLite's one write lock for its whole transaction, so no other write can run inside it.");

        // Arrange
        var otherId = await InsertJobAsync(State.Failed);
        var lateId = Guid.NewGuid();
        var competitor = new DeleteBeforeTheFirstUpdate(_fixture, lateId, insertAfterTheLock: true);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(CreateContextWith(competitor));
        var result = await svc.BulkDeleteJobs([lateId, otherId]);

        // Assert
        competitor.Deleted.ShouldBeTrue("the other caller did not delete the late job");
        result.Succeeded.ShouldBe(1);
        result.Skipped.ShouldBe(1);
        var readCtx = _fixture.CreateContext();
        var deletedLogs = await readCtx.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.EventType == "Deleted")
            .GroupBy(x => x.JobId)
            .Select(x => new { JobId = x.Key, Count = x.Count() })
            .ToDictionaryAsync(x => x.JobId, x => x.Count, Xunit.TestContext.Current.CancellationToken);
        deletedLogs[lateId].ShouldBe(1);
        deletedLogs[otherId].ShouldBe(1);
        var deletedCounted = await readCtx.Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key == "stats:deleted")
            .SumAsync(x => (long)x.Value, Xunit.TestContext.Current.CancellationToken);
        deletedCounted.ShouldBe(1);
    }

    // Delete after Cancel, while the job is still running: the delete wins, so the job ends Deleted.
    [TimedFact]
    public async Task DeleteJob_WhenACancelIsPending_BecomesADelete()
    {
        // Arrange
        var jobId = await InsertJobAsync(State.Processing, CancellationMode.GracefulFail);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.DeleteJob(jobId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstAsync(x => x.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.CurrentState.ShouldBe(State.Processing);
        job.CancellationMode.ShouldBe(CancellationMode.Graceful);
    }

    [TimedFact]
    public async Task DeleteJob_WhenNotProcessing_SetsStateToDeleted()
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
        job.CancellationMode.ShouldBe(CancellationMode.None);
        job.ExpireAt.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task DeleteJob_WhenFailed_SetsStateToDeleted()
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
        await svc.DeleteJob(jobId);

        // Assert
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstOrDefaultAsync(j => j.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.ShouldNotBeNull();
        job.CurrentState.ShouldBe(State.Deleted);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        job.ExpireAt.ShouldNotBeNull();
    }

    private async Task AssertUntouchedAsync(Guid jobId)
    {
        var readCtx = _fixture.CreateContext();
        var job = await readCtx.Set<Job>().FirstAsync(x => x.Id == jobId, Xunit.TestContext.Current.CancellationToken);
        job.CurrentState.ShouldBe(State.Processing);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        job.ExpireAt.ShouldBeNull();
        (await readCtx.Set<JobLog>().CountAsync(x => x.JobId == jobId, Xunit.TestContext.Current.CancellationToken)).ShouldBe(0);
        (await readCtx.Set<Counter>().CountAsync(Xunit.TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    // Whether a session of this database is waiting on a row lock.
    private async Task<bool> IsWaitingOnALockAsync()
    {
        await using var ctx = _fixture.CreateContext();
        var sql = ctx.Database.IsNpgsql()
            ? "SELECT COUNT(*)::int AS \"Value\" FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database()"
            : "SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests WHERE blocking_session_id <> 0 AND database_id = DB_ID()";

        return await ctx.Database.SqlQueryRaw<int>(sql).SingleAsync(Xunit.TestContext.Current.CancellationToken) > 0;
    }

    private TestContext CreateContextWith(IInterceptor interceptor)
    {
        using var baseCtx = _fixture.CreateContext();
        var options = new DbContextOptionsBuilder<TestContext>((DbContextOptions<TestContext>)baseCtx.GetService<IDbContextOptions>())
            .AddInterceptors(interceptor)
            .Options;

        return new TestContext(options);
    }

    private async Task<Guid> InsertJobAsync(State state, CancellationMode mode = CancellationMode.None, JobKind kind = JobKind.Job, Guid? parent = null, Guid? id = null)
    {
        var ctx = _fixture.CreateContext();
        var jobId = id ?? Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
            ParentJobId = parent,
            Kind = kind,
            CurrentState = state,
            CancellationMode = mode,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        return jobId;
    }

    // Before the first UPDATE the bulk delete sends, another caller tries to delete one job on a connection of its
    // own, with a lock it does not wait for: it deletes the job (and logs it, as DeleteJob does) only if the row is
    // free. No sleep: the attempt ends at once either way.
    private sealed class DeleteBeforeTheFirstUpdate : DbCommandInterceptor
    {
        // SQL Server's update starts with SET NOCOUNT OFF.
        private static readonly Regex UpdateStatement = new(@"^\s*(SET NOCOUNT OFF;\s*)?UPDATE\b", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(1));

        // The providers' row-lock statements (PostgreSQL, SQL Server).
        private static readonly Regex LockStatement = new(@"FOR NO KEY UPDATE|UPDLOCK", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(1));
        private readonly IDatabaseFixture _fixture;
        private readonly Guid _jobId;
        private readonly bool _insertAfterTheLock;
        private int _inserted;
        private int _tried;

        public DeleteBeforeTheFirstUpdate(IDatabaseFixture fixture, Guid jobId, bool insertAfterTheLock = false)
        {
            _fixture = fixture;
            _jobId = jobId;
            _insertAfterTheLock = insertAfterTheLock;
        }

        public bool Tried => Volatile.Read(ref _tried) == 1;

        public bool Deleted { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (UpdateStatement.IsMatch(command.CommandText) && Interlocked.Exchange(ref _tried, 1) == 0)
            {
                Deleted = await TryDeleteAsync(cancellationToken);
            }

            return result;
        }

        // A publisher commits the job just after the bulk delete's lock statement, which therefore did not lock it.
        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (_insertAfterTheLock && LockStatement.IsMatch(command.CommandText) && Interlocked.Exchange(ref _inserted, 1) == 0)
            {
                await using var ctx = _fixture.CreateContext();
                ctx.Set<Job>().Add(new Job
                {
                    Id = _jobId,
                    Kind = JobKind.Job,
                    CurrentState = State.Failed,
                    CreateTime = DateTime.UtcNow,
                    ScheduleTime = DateTime.UtcNow,
                    Queue = "default",
                });
                await ctx.SaveChangesAsync(cancellationToken);
            }

            return result;
        }

        private async Task<bool> TryDeleteAsync(CancellationToken cancellationToken)
        {
            await using var ctx = _fixture.CreateContext();
            var job = ctx.Model.FindEntityType(typeof(Job))!;
            var schema = job.GetSchema();
            var table = job.GetTableName()!;
            var id = job.FindProperty(nameof(Job.Id))!.GetColumnName();
            var noWaitLock = ctx.Database.IsNpgsql()
                ? $"SELECT \"{id}\" FROM \"{schema}\".\"{table}\" WHERE \"{id}\" = {{0}} FOR UPDATE NOWAIT"
                : $"SELECT [{id}] FROM [{schema}].[{table}] WITH (UPDLOCK, ROWLOCK, NOWAIT) WHERE [{id}] = {{0}}";

            await using var transaction = await ctx.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                await ctx.Database.ExecuteSqlRawAsync(noWaitLock, [_jobId], cancellationToken);
            }
            catch (DbException)
            {
                // The row is locked: the bulk delete holds it.
                return false;
            }

            await ctx.Set<Job>()
                .Where(x => x.Id == _jobId)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.CurrentState, State.Deleted), cancellationToken);
            ctx.Set<JobLog>().Add(new JobLog
            {
                JobId = _jobId,
                EventType = "Deleted",
                Timestamp = DateTime.UtcNow,
                Level = "Information",
                Message = $"Job {_jobId} was deleted",
            });
            await ctx.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return true;
        }
    }

    // Records the ids every LockJobsByIdWaitAsync call locks, and forwards each call.
    internal class LockedIds : DispatchProxy
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Guid> _locked = new();
        private IWarpSqlQueries<TestContext> _target = null!;

        public IReadOnlyCollection<Guid> Locked => [.. _locked];

        public static IWarpSqlQueries<TestContext> Wrap(IWarpSqlQueries<TestContext> target)
        {
            var proxy = Create<IWarpSqlQueries<TestContext>, LockedIds>();
            ((LockedIds)(object)proxy)._target = target;

            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (string.Equals(targetMethod.Name, nameof(IWarpSqlQueries<TestContext>.LockJobsByIdWaitAsync), StringComparison.Ordinal))
            {
                foreach (var id in (IReadOnlyList<Guid>)args![1]!)
                {
                    _locked.Enqueue(id);
                }
            }

            try
            {
                return targetMethod.Invoke(_target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    // As the bulk delete's first plain read closes (before its transaction and its lock), another caller requeues
    // the job, as RequeueJob does. No transaction and no SQLite write gate are held then.
    private sealed class RequeueBeforeTheTransaction : DbCommandInterceptor
    {
        private readonly IDatabaseFixture _fixture;
        private readonly Guid _jobId;
        private int _fired;

        public RequeueBeforeTheTransaction(IDatabaseFixture fixture, Guid jobId)
        {
            _fixture = fixture;
            _jobId = jobId;
        }

        public bool Requeued { get; private set; }

        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await using var ctx = _fixture.CreateContext();
                Requeued = await ctx.Set<Job>()
                    .Where(x => x.Id == _jobId)
                    .ExecuteUpdateAsync(x => x.SetProperty(p => p.CurrentState, State.Enqueued)) == 1;
            }

            return result;
        }
    }

    // Holds every read sent outside a transaction once the first transaction began, until the other caller committed:
    // a retry that repeated the call's first read would then see the other caller's change for certain.
    private sealed class HoldReadsAfterTheFirstTransaction : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Transactions { get; private set; }

        public void Release() => _released.TrySetResult();

        public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            Transactions++;

            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Transactions > 0 && command.Transaction is null)
            {
                await _released.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    // Fails the first commit with an error that it classifies as a deadlock itself.
    private sealed class FailTheFirstCommit : DbTransactionInterceptor, IDatabaseExceptionClassifier
    {
        private const string Failure = "deadlock at commit";
        private int _commits;
        private int _transactions;

        public Action? OnSecondTransaction { get; set; }

        public bool IsUniqueConstraintViolation(DbUpdateException ex) => false;

        public bool IsTransientDeadlock(Exception ex) => string.Equals(ex.Message, Failure, StringComparison.Ordinal);

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (++_transactions == 2)
            {
                OnSecondTransaction?.Invoke();
            }

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (++_commits == 1)
            {
                throw new InvalidOperationException(Failure);
            }

            return ValueTask.FromResult(result);
        }
    }
}
