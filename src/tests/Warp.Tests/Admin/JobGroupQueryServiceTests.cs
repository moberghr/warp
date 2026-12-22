using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Admin;

[GenerateDatabaseTests]
public abstract class JobGroupQueryServiceTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected JobGroupQueryServiceTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task GetJobGroups_Message_ReturnsMessageKindJobs()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        for (var i = 0; i < 2; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Message,
                CurrentState = State.Processing,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
            });
        }

        ctx.Set<Job>().Add(new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Batch,
            CurrentState = State.Awaiting,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroups(JobKind.Message, new BaseListRequest { Page = 0, PageSize = 20 });

        // Assert
        result.TotalCount.ShouldBe(2);
    }

    [TimedFact]
    public async Task GetJobGroups_Batch_ReturnsBatchKindJobs()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Message,
            CurrentState = State.Processing,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });

        for (var i = 0; i < 2; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Batch,
                CurrentState = State.Awaiting,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroups(JobKind.Batch, new BaseListRequest { Page = 0, PageSize = 20 });

        // Assert
        result.TotalCount.ShouldBe(2);
    }

    [TimedFact]
    public async Task GetJobGroups_WithStateFilter_FiltersCorrectly()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Message,
            CurrentState = State.Enqueued,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        ctx.Set<Job>().Add(new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Message,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroups(JobKind.Message, new BaseListRequest { Page = 0, PageSize = 20 }, state: "completed");

        // Assert
        result.TotalCount.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetJobGroupById_ReturnsDetailWithSpawnedJobsCount()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var messageId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = messageId,
            Kind = JobKind.Message,
            CurrentState = State.Processing,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });

        for (var i = 0; i < 3; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Enqueued,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                ParentJobId = messageId,
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroupById(messageId);

        // Assert
        result.ShouldNotBeNull();
        result.SpawnedJobsCount.ShouldBe(3);
    }

    [TimedFact]
    public async Task GetJobGroupById_ManyContinuationsAndChattyLogs_CapsListAndKeepsLifecycleOnly()
    {
        var batchId = Guid.NewGuid();
        var start = DateTime.UtcNow.AddMinutes(-10);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(new Job { Id = batchId, Kind = JobKind.Batch, CurrentState = State.Completed, CreateTime = start, ScheduleTime = start, Queue = "default" });
        for (var i = 0; i < UnifiedJobDetailModel.MaxRelatedJobs + 5; i++)
        {
            ctx.Set<Job>().Add(new Job { Id = Guid.NewGuid(), Kind = JobKind.Batch, ParentJobId = batchId, CurrentState = State.Awaiting, CreateTime = start.AddSeconds(i), ScheduleTime = start, Queue = "default" });
        }

        ctx.Set<JobLog>().Add(new JobLog { JobId = batchId, EventType = "Created", Timestamp = start, Level = "Information", Message = string.Empty });
        ctx.Set<JobLog>().Add(new JobLog { JobId = batchId, EventType = "Log", Timestamp = start.AddSeconds(1), Level = "Information", Message = "output" });
        ctx.Set<JobLog>().Add(new JobLog { JobId = batchId, EventType = "Progress", Timestamp = start.AddSeconds(2), Level = "Information", Message = string.Empty, Name = string.Empty, Value = 50 });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroupById(batchId);

        result.ShouldNotBeNull();
        result.Continuations.Count.ShouldBe(UnifiedJobDetailModel.MaxRelatedJobs);
        result.ContinuationCount.ShouldBe(UnifiedJobDetailModel.MaxRelatedJobs + 5);
        result.Logs.ShouldHaveSingleItem().EventType.ShouldBe("Created");
    }

    [TimedFact]
    public async Task GetJobGroupById_NonExistent_ReturnsNull()
    {
        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroupById(Guid.NewGuid());

        // Assert
        result.ShouldBeNull();
    }

    [TimedFact]
    public async Task GetJobGroupJobs_ReturnsChildJobs()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var batchId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = batchId,
            Kind = JobKind.Batch,
            CurrentState = State.Awaiting,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });

        for (var i = 0; i < 3; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Enqueued,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                ParentJobId = batchId,
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroupJobs(batchId, new BaseListRequest { Page = 0, PageSize = 20 });

        // Assert
        result.TotalCount.ShouldBe(3);
    }

    [TimedFact]
    public async Task GetJobGroupJobCounts_ReturnsStateBreakdown()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var batchId = Guid.NewGuid();
        ctx.Set<Job>().Add(new Job
        {
            Id = batchId,
            Kind = JobKind.Batch,
            CurrentState = State.Awaiting,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        });

        for (var i = 0; i < 2; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Completed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                ParentJobId = batchId,
            });
        }

        ctx.Set<Job>().Add(new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Failed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            ParentJobId = batchId,
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroupJobCounts(batchId);

        // Assert
        result["completed"].ShouldBe(2);
        result["failed"].ShouldBe(1);
    }

    [TimedTheory]
    [InlineData("processing", State.Processing)]
    [InlineData("awaiting", State.Awaiting)]
    [InlineData("completed", State.Completed)]
    [InlineData("failed", State.Failed)]
    [InlineData("deleted", State.Deleted)]
    public async Task GetJobGroups_BatchStateFilter_ReturnsOnlyBatchesInThatState(string filter, State expected)
    {
        // Arrange — one batch per filterable state.
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(new[] { State.Processing, State.Awaiting, State.Completed, State.Failed, State.Deleted }
            .Select(x => NewJob(JobKind.Batch, x, Now)));
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroups(JobKind.Batch, Page, filter);

        // Assert
        result.Items.ShouldHaveSingleItem().CurrentState.ShouldBe(expected);
    }

    [TimedTheory]
    [InlineData("enqueued", State.Enqueued)]
    [InlineData("processing", State.Processing)]
    [InlineData("completed", State.Completed)]
    [InlineData("failed", State.Failed)]
    public async Task GetJobGroups_MessageStateFilter_ReturnsOnlyMessagesInThatState(string filter, State expected)
    {
        // Arrange — one message per filterable state.
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(new[] { State.Enqueued, State.Processing, State.Completed, State.Failed }
            .Select(x => NewJob(JobKind.Message, x, Now)));
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroups(JobKind.Message, Page, filter);

        // Assert
        result.Items.ShouldHaveSingleItem().CurrentState.ShouldBe(expected);
    }

    [TimedFact]
    public async Task GetJobGroups_TwoMessagesWithMixedChildren_ReturnsNewestFirstWithJobOnlyCounts()
    {
        // Arrange — the newer message has 5 child jobs (3 completed, 1 failed, 1 enqueued) and 3 child
        // groups (completed and failed), which the job counts leave out.
        var older = NewJob(JobKind.Message, State.Completed, Now.AddMinutes(-1));
        var newer = NewJob(JobKind.Message, State.Processing, Now);
        newer.Type = "Acme.OrderPlaced";
        newer.Message = "{\"orderId\":7}";
        newer.Queue = "orders";
        newer.JobCount = 5;
        newer.ContinuationOptions = ContinuationOptions.OnAnyFinishedState;
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(older, newer);
        ctx.Set<Job>().AddRange(
            Child(newer.Id, JobKind.Job, State.Completed),
            Child(newer.Id, JobKind.Job, State.Completed),
            Child(newer.Id, JobKind.Job, State.Completed),
            Child(newer.Id, JobKind.Job, State.Failed),
            Child(newer.Id, JobKind.Job, State.Enqueued),
            Child(newer.Id, JobKind.Batch, State.Completed),
            Child(newer.Id, JobKind.Batch, State.Failed),
            Child(newer.Id, JobKind.Batch, State.Failed));
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroups(JobKind.Message, Page);

        // Assert
        result.Items.Select(x => x.Id).ShouldBe([newer.Id, older.Id]);
        var group = result.Items[0];
        group.Kind.ShouldBe(JobKind.Message);
        group.Type.ShouldBe("Acme.OrderPlaced");
        group.Payload.ShouldBe("{\"orderId\":7}");
        group.Queue.ShouldBe("orders");
        group.CurrentState.ShouldBe(State.Processing);
        group.JobCount.ShouldBe(5);
        group.CreateTime.ShouldBe(Now);
        group.ContinuationOptions.ShouldBe(ContinuationOptions.OnAnyFinishedState);
        group.TotalJobs.ShouldBe(5);
        group.CompletedJobs.ShouldBe(3);
        group.FailedJobs.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetJobGroupById_ContinuationBatchOfAMessage_MapsTheGroupAndItsParentKind()
    {
        // Arrange — a batch continuing a message, with a job of its own and an unrelated job beside it.
        var message = NewJob(JobKind.Message, State.Completed, Now.AddMinutes(-1));
        var batch = NewJob(JobKind.Batch, State.Processing, Now);
        batch.ParentJobId = message.Id;
        batch.Type = "Acme.Reconcile";
        batch.Message = "{}";
        batch.Queue = "reports";
        batch.JobCount = 1;
        batch.ContinuationOptions = ContinuationOptions.OnlyOnSucceeded;
        batch.TraceId = Guid.NewGuid();
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(message, batch, Child(batch.Id, JobKind.Job, State.Enqueued), NewJob(JobKind.Job, State.Enqueued, Now));
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroupById(batch.Id);

        // Assert
        result.ShouldNotBeNull();
        result.Id.ShouldBe(batch.Id);
        result.Kind.ShouldBe(JobKind.Batch);
        result.Type.ShouldBe("Acme.Reconcile");
        result.Payload.ShouldBe("{}");
        result.Queue.ShouldBe("reports");
        result.CurrentState.ShouldBe(State.Processing);
        result.JobCount.ShouldBe(1);
        result.CreateTime.ShouldBe(Now);
        result.ContinuationOptions.ShouldBe(ContinuationOptions.OnlyOnSucceeded);
        result.ParentJobId.ShouldBe(message.Id);
        result.ParentJobKind.ShouldBe(JobKind.Message);
        result.TraceId.ShouldBe(batch.TraceId);
        result.SpawnedJobsCount.ShouldBe(1);
        result.TotalJobs.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetJobGroupById_TopLevelMessage_HasNoParentKind()
    {
        // Arrange
        var message = NewJob(JobKind.Message, State.Completed, Now);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(message);
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroupById(message.Id);

        // Assert
        result.ShouldNotBeNull();
        result.ParentJobKind.ShouldBeNull();
    }

    [TimedFact]
    public async Task GetJobGroupById_IdOfAPlainJob_ReturnsNull()
    {
        // Arrange — a message exists too, so a query that dropped the kind check would find something.
        var job = NewJob(JobKind.Job, State.Enqueued, Now);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(job, NewJob(JobKind.Message, State.Processing, Now));
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroupById(job.Id);

        // Assert
        result.ShouldBeNull();
    }

    [TimedFact]
    public async Task GetJobGroupById_LogsAndContinuationsInsertedOutOfOrder_ReturnsBothOldestFirst()
    {
        // Arrange
        var batch = NewJob(JobKind.Batch, State.Completed, Now.AddMinutes(-10));
        var later = Child(batch.Id, JobKind.Batch, State.Awaiting);
        later.CreateTime = Now.AddMinutes(-1);
        later.Type = "Acme.Later";
        later.HandlerType = "Acme.LaterHandler";
        var earlier = Child(batch.Id, JobKind.Batch, State.Awaiting);
        earlier.CreateTime = Now.AddMinutes(-2);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(batch, later, earlier);
        ctx.Set<JobLog>().AddRange(
            new JobLog { JobId = batch.Id, EventType = "Completed", Timestamp = Now.AddMinutes(-3), Level = "Information", Message = "done" },
            new JobLog { JobId = batch.Id, EventType = "Created", Timestamp = Now.AddMinutes(-10), Level = "Information", Message = "created" });
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroupById(batch.Id);

        // Assert
        result.ShouldNotBeNull();
        result.Logs.Select(x => x.EventType).ShouldBe(["Created", "Completed"]);
        result.Continuations.Select(x => x.Id).ShouldBe([earlier.Id, later.Id]);
        var continuation = result.Continuations[1];
        continuation.Kind.ShouldBe(JobKind.Batch);
        continuation.CurrentState.ShouldBe(State.Awaiting);
        continuation.Type.ShouldBe("Acme.Later");
        continuation.HandlerType.ShouldBe("Acme.LaterHandler");
    }

    [TimedTheory]
    [InlineData("awaiting", State.Awaiting)]
    [InlineData("enqueued", State.Enqueued)]
    [InlineData("processing", State.Processing)]
    [InlineData("completed", State.Completed)]
    [InlineData("failed", State.Failed)]
    [InlineData("deleted", State.Deleted)]
    [InlineData("Scheduled", State.Scheduled)]
    public async Task GetJobGroupJobs_StateFilter_ReturnsOnlyChildJobsInThatState(string filter, State expected)
    {
        // Arrange — one child job per state.
        var batch = NewJob(JobKind.Batch, State.Processing, Now);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(batch);
        ctx.Set<Job>().AddRange(Enum.GetValues<State>().Select(x => Child(batch.Id, JobKind.Job, x)));
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroupJobs(batch.Id, Page, filter);

        // Assert
        result.Items.ShouldHaveSingleItem().CurrentState.ShouldBe(expected);
    }

    [TimedTheory]
    [InlineData("gone")]
    [InlineData("3")]
    [InlineData("Enqueued,Awaiting")]
    public async Task GetJobGroupJobs_NotOneDeclaredStateName_Throws(string state)
    {
        var batch = NewJob(JobKind.Batch, State.Processing, Now);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(batch);
        ctx.Set<Job>().Add(Child(batch.Id, JobKind.Job, State.Failed));
        await ctx.SaveChangesAsync(Ct);

        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());

        await Should.ThrowAsync<ArgumentException>(() => svc.GetJobGroupJobs(batch.Id, Page, state));
    }

    [TimedFact]
    public async Task GetJobGroupJobs_ChildrenAndUnrelatedRows_ReturnsOnlyChildJobsNewestFirst()
    {
        // Arrange — besides two child jobs: a child batch and an unrelated job, neither of which belongs.
        var batch = NewJob(JobKind.Batch, State.Processing, Now.AddMinutes(-5));
        var older = Child(batch.Id, JobKind.Job, State.Completed);
        older.CreateTime = Now.AddMinutes(-2);
        var newer = Child(batch.Id, JobKind.Job, State.Enqueued);
        newer.CreateTime = Now.AddMinutes(-1);
        newer.Type = "Acme.Step";
        newer.Message = "{\"step\":2}";
        newer.HandlerType = "Acme.StepHandler";
        newer.CancellationMode = CancellationMode.Graceful;
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(batch, older, newer, Child(batch.Id, JobKind.Batch, State.Awaiting), NewJob(JobKind.Job, State.Enqueued, Now));
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroupJobs(batch.Id, Page);

        // Assert
        result.Items.Select(x => x.Id).ShouldBe([newer.Id, older.Id]);
        var job = result.Items[0];
        job.Type.ShouldBe("Acme.Step");
        job.Message.ShouldBe("{\"step\":2}");
        job.CreateTime.ShouldBe(Now.AddMinutes(-1));
        job.ScheduleTime.ShouldBe(Now);
        job.CurrentState.ShouldBe(State.Enqueued);
        job.CancellationMode.ShouldBe(CancellationMode.Graceful);
        job.HandlerType.ShouldBe("Acme.StepHandler");
    }

    [TimedFact]
    public async Task GetJobGroupJobCounts_ChildrenAndUnrelatedRows_CountsOnlyChildJobs()
    {
        // Arrange
        var batch = NewJob(JobKind.Batch, State.Processing, Now);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(
            batch,
            Child(batch.Id, JobKind.Job, State.Completed),
            Child(batch.Id, JobKind.Batch, State.Completed),
            NewJob(JobKind.Job, State.Completed, Now));
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroupJobCounts(batch.Id);

        // Assert
        result.ShouldBe(new Dictionary<string, int> { ["completed"] = 1 });
    }

    [TimedFact]
    public async Task GetJobGroups_BatchWithADeletedChild_CountsTheDeletedChild()
    {
        // Arrange — an ended batch: 2 completed, 1 failed and 1 deleted child job; a deleted child group is left out.
        var batch = NewJob(JobKind.Batch, State.Completed, Now);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(batch);
        ctx.Set<Job>().AddRange(
            Child(batch.Id, JobKind.Job, State.Completed),
            Child(batch.Id, JobKind.Job, State.Completed),
            Child(batch.Id, JobKind.Job, State.Failed),
            Child(batch.Id, JobKind.Job, State.Deleted),
            Child(batch.Id, JobKind.Batch, State.Deleted));
        await ctx.SaveChangesAsync(Ct);

        // Act
        var svc = new JobGroupQueryService<TestContext>(_fixture.CreateContext());
        var result = await svc.GetJobGroups(JobKind.Batch, Page);

        // Assert
        var group = result.Items.Single(x => x.Id == batch.Id);
        group.TotalJobs.ShouldBe(4);
        group.CompletedJobs.ShouldBe(2);
        group.FailedJobs.ShouldBe(1);
        group.DeletedJobs.ShouldBe(1);
    }

    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private static BaseListRequest Page => new() { Page = 0, PageSize = 20 };

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private static Job NewJob(JobKind kind, State state, DateTime createTime)
    {
        return new Job
        {
            Id = Guid.NewGuid(),
            Kind = kind,
            CurrentState = state,
            CreateTime = createTime,
            ScheduleTime = Now,
            Queue = "default",
        };
    }

    private static Job Child(Guid parentId, JobKind kind, State state)
    {
        var job = NewJob(kind, state, Now);
        job.ParentJobId = parentId;

        return job;
    }
}
