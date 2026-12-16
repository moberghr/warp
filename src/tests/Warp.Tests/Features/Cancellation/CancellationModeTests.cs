using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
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

    private async Task<Guid> InsertJobAsync(State state, CancellationMode mode = CancellationMode.None, JobKind kind = JobKind.Job)
    {
        var ctx = _fixture.CreateContext();
        var jobId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = jobId,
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
}
