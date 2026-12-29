using Shouldly;
using Warp.Core;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.Admin;

// The dashboard job lists' queue filter: Enqueued, Scheduled, Processing, Awaiting and Failed narrow by queue, the other
// states ignore it, and the per-queue counts cover only those five states.
[GenerateDatabaseTests]
public abstract class JobQueueFilterTestsBase : IAsyncLifetime
{
    private static readonly DateTime Past = DateTime.UtcNow.AddHours(-1);

    private static readonly BaseListRequest FirstPage = new() { Page = 0, PageSize = 20 };

    private readonly IDatabaseFixture _fixture;

    protected JobQueueFilterTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task GetJobsList_EnqueuedFilteredByTwoQueues_ReturnsOnlyThoseQueuesWithTheirNames()
    {
        await SaveAsync(NewJob(State.Enqueued, "io"), NewJob(State.Enqueued, "reports"), NewJob(State.Enqueued, "default"));

        var page = await Queries().GetJobsList(FirstPage, State.Enqueued, queues: ["io", "reports"]);

        page.TotalCount.ShouldBe(2);
        page.Items.Select(x => x.Queue).OrderBy(x => x, StringComparer.Ordinal).ShouldBe(["io", "reports"]);
    }

    [TimedFact]
    public async Task GetJobsList_EmptyQueueList_ReturnsEveryQueue()
    {
        await SaveAsync(NewJob(State.Enqueued, "io"), NewJob(State.Enqueued, "default"));

        var page = await Queries().GetJobsList(FirstPage, State.Enqueued, queues: []);

        page.TotalCount.ShouldBe(2);
    }

    [TimedFact]
    public async Task GetJobsList_FailedFilteredByQueue_ReturnsOnlyThatQueue()
    {
        await SaveAsync(NewJob(State.Failed, "io"), NewJob(State.Failed, "default"));

        var page = await Queries().GetJobsList(FirstPage, State.Failed, queues: ["io"]);

        page.Items.Select(x => x.Queue).ShouldBe(["io"]);
    }

    [TimedFact]
    public async Task GetJobsList_CompletedWithAQueue_IgnoresTheFilter()
    {
        await SaveAsync(NewJob(State.Completed, "io"), NewJob(State.Completed, "default"));

        var page = await Queries().GetJobsList(FirstPage, State.Completed, queues: ["io"]);

        page.TotalCount.ShouldBe(2);
    }

    [TimedFact]
    public async Task GetScheduledJobs_FilteredByQueue_ReturnsOnlyThatQueue()
    {
        await SaveAsync(NewJob(State.Scheduled, "io"), NewJob(State.Scheduled, "default"));

        var page = await Queries().GetScheduledJobs(FirstPage, ["io"]);

        page.Items.Select(x => x.Queue).ShouldBe(["io"]);
    }

    [TimedFact]
    public async Task GetJobStatesInProcess_FilteredByQueue_ReturnsOnlyThatQueue()
    {
        await SaveAsync(NewJob(State.Processing, "io"), NewJob(State.Processing, "default"));

        var page = await Queries().GetJobStatesInProcess(FirstPage, ["io"]);

        page.Items.Select(x => x.Queue).ShouldBe(["io"]);
    }

    [TimedFact]
    public async Task GetAwaitingJobs_FilteredByQueue_ReturnsOnlyThatQueue()
    {
        await SaveAsync(NewJob(State.Awaiting, "io"), NewJob(State.Awaiting, "default"));

        var page = await Queries().GetAwaitingJobs(FirstPage, ["io"]);

        page.Items.Select(x => x.Queue).ShouldBe(["io"]);
    }

    [TimedFact]
    public async Task GetFailedJobsByType_FilteredByQueue_ReturnsOnlyThatQueue()
    {
        await SaveAsync(NewJob(State.Failed, "io"), NewJob(State.Failed, "default"));

        var page = await Queries().GetFailedJobsByType(FirstPage, "Acme.Send", ["io"]);

        page.Items.Select(x => x.Queue).ShouldBe(["io"]);
    }

    [TimedFact]
    public async Task GetQueueCounts_Enqueued_CountsEachDueQueueInNameOrder()
    {
        var future = NewJob(State.Enqueued, "later");
        future.ScheduleTime = DateTime.UtcNow.AddHours(1);
        await SaveAsync(NewJob(State.Enqueued, "io"), NewJob(State.Enqueued, "io"), NewJob(State.Enqueued, "default"), NewJob(State.Failed, "io"), future);

        var counts = await Queries().GetQueueCounts(State.Enqueued);

        counts.Select(x => (x.Queue, x.Count)).ShouldBe([("default", 1), ("io", 2)]);
    }

    [TimedFact]
    public async Task GetQueueCounts_Completed_ReturnsNone()
    {
        await SaveAsync(NewJob(State.Completed, "io"));

        var counts = await Queries().GetQueueCounts(State.Completed);

        counts.ShouldBeEmpty();
    }

    private static Job NewJob(State state, string queue) => new()
    {
        Id = Guid.NewGuid(),
        Kind = JobKind.Job,
        Type = "Acme.Send",
        CurrentState = state,
        CreateTime = Past,
        ScheduleTime = Past,
        Queue = queue,
    };

    private JobQueryService<TestContext> Queries() => new(_fixture.CreateContext(), TimeProvider.System);

    private async Task SaveAsync(params Job[] jobs)
    {
        await using var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(jobs);
        await ctx.SaveChangesAsync(Ct);
    }
}
