using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.Worker;

// The batched completion runs without a caller transaction when nothing else is saved with it (CompletionBatch),
// so the statement has to be atomic by itself: a job must never be left Completed without its log rows. On
// PostgreSQL it is one statement; on SQL Server it is two (the update, then the log rows it allows), which the
// provider wraps in a transaction of its own. Without that, SQL Server committed the update and lost the logs.
[GenerateDatabaseTests]
public abstract class CompleteJobsAtomicityTestsBase : IAsyncLifetime
{
    private static readonly DateTime ClaimedAt = new(2026, 4, 17, 10, 0, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;

    protected CompleteJobsAtomicityTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task CompleteJobsAsync_NoCallerTransactionAndALogRowTheDatabaseRefuses_LeavesTheJobAsItWas()
    {
        // Arrange — a log row whose id is already taken: the log insert fails after the job update ran.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var job = await InsertProcessingJobAsync();
        var takenLogId = Guid.NewGuid();
        await using (var insert = _fixture.CreateContext())
        {
            insert.Set<JobLog>().Add(Log(job.Id, takenLogId));
            await insert.SaveChangesAsync(ct);
        }

        var finished = new Job
        {
            Id = job.Id,
            CurrentState = State.Completed,
            ScheduleTime = ClaimedAt,
            ExpireAt = ClaimedAt.AddDays(1),
        };

        // Act
        await using (var context = _fixture.CreateContext())
        {
            await Should.ThrowAsync<DbException>(() => TestTasks.QueriesFor(context).CompleteJobsAsync(
                context, [finished], [JobRunOwner.Of(job, Guid.NewGuid())], [Log(job.Id, takenLogId)], ct));
        }

        // Assert
        await using var read = _fixture.CreateContext();
        var row = await read.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == job.Id, ct);
        row.CurrentState.ShouldBe(State.Processing);
        row.RunId.ShouldBe(job.RunId);
        (await read.Set<JobLog>().CountAsync(x => x.JobId == job.Id, ct)).ShouldBe(1);
    }

    private static JobLog Log(Guid jobId, Guid id) => new()
    {
        Id = id,
        JobId = jobId,
        EventType = "Completed",
        Timestamp = ClaimedAt,
        Level = "Information",
        Message = $"Job {jobId} completed",
    };

    private async Task<Job> InsertProcessingJobAsync()
    {
        var job = new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Processing,
            Type = "test",
            Message = "{}",
            CreateTime = ClaimedAt,
            ScheduleTime = ClaimedAt,
            Queue = "default",
            CurrentWorkerId = Guid.NewGuid(),
            LastKeepAlive = ClaimedAt,
            RunId = Guid.NewGuid(),
        };
        await using var insert = _fixture.CreateContext();
        insert.Set<Job>().Add(job);
        await insert.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        return job;
    }
}
