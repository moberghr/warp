using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Helper;
using Warp.Core.Retry;
using Warp.Core.Services;
using Warp.Core.Testing;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Testing;

// IWarpJobRunner as an application's test uses it: the server registered, Warp's hosted services removed, so nothing
// claims a job but the runner, and each call runs one job to the end of its attempt.
[GenerateDatabaseTests]
public abstract class WarpJobRunnerTestsBase : IntegrationTestBase
{
    protected WarpJobRunnerTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedFact]
    public async Task RunNextAsync_EnqueuedJob_RunsItsHandlerAndReturnsCompleted()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var counter = new CounterService();
        await using var server = await StartAsync(services => services.AddSingleton(counter));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new CounterRequest());
        await publisher.SaveChangesAsync(ct);

        var outcome = await server.JobRunner.RunNextAsync<CounterRequest>(ct);

        outcome.ShouldBe(new(jobId, State.Completed));
        counter.Counter.ShouldBe(1);
        (await StateOf(jobId)).ShouldBe(State.Completed);
    }

    [TimedFact]
    public async Task RunNextAsync_OlderJobOfAnotherTypeInTheSameQueue_RunsOnlyTheRequestedType()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var older = await publisher.Enqueue(new ThrowExceptionRequest());
        var requested = await publisher.Enqueue(new UnitRequest());
        await publisher.SaveChangesAsync(ct);

        var outcome = await server.JobRunner.RunNextAsync<UnitRequest>(ct);

        outcome.ShouldBe(new(requested, State.Completed));
        (await StateOf(older)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RunNextAsync_TwoJobsOfTheType_RunsTheOlderOneFirst()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var later = await publisher.Enqueue(new UnitRequest(), new JobParameters { ScheduleTime = DateTime.UtcNow.AddSeconds(-1) });
        var earlier = await publisher.Enqueue(new UnitRequest(), new JobParameters { ScheduleTime = DateTime.UtcNow.AddSeconds(-2) });
        await publisher.SaveChangesAsync(ct);

        var outcome = await server.JobRunner.RunNextAsync<UnitRequest>(ct);

        outcome.JobId.ShouldBe(earlier);
        (await StateOf(later)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RunNextAsync_FailingHandlerWithAnImmediateRetry_LeavesItEnqueuedAndTheNextCallFailsIt()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new ThrowExceptionRequest(), new JobParameters().WithRetry(1, [0]));
        await publisher.SaveChangesAsync(ct);

        var first = await server.JobRunner.RunNextAsync<ThrowExceptionRequest>(ct);
        var second = await server.JobRunner.RunNextAsync<ThrowExceptionRequest>(ct);

        first.ShouldBe(new(jobId, State.Enqueued));
        second.ShouldBe(new(jobId, State.Failed));
    }

    [TimedFact]
    public async Task RunNextAsync_FailingHandlerWithADelayedRetry_LeavesItScheduled()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new ThrowExceptionRequest(), new JobParameters().WithRetry(1, [3600]));
        await publisher.SaveChangesAsync(ct);

        var outcome = await server.JobRunner.RunNextAsync<ThrowExceptionRequest>(ct);

        outcome.ShouldBe(new(jobId, State.Scheduled));
    }

    [TimedFact]
    public async Task RunNextAsync_NoWaitingJobOfTheType_ThrowsNamingWhatThereIsAndChangesNothing()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var scheduled = await publisher.Enqueue(new UnitRequest(), new JobParameters { ScheduleTime = DateTime.UtcNow.AddHours(1) });
        await publisher.SaveChangesAsync(ct);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => server.JobRunner.RunNextAsync<UnitRequest>(ct));

        error.Message.ShouldContain(typeof(UnitRequest).FullName!);
        error.Message.ShouldContain("1 Scheduled in queue 'default'");
        (await StateOf(scheduled)).ShouldBe(State.Scheduled);
    }

    [TimedFact]
    public async Task RunNextAsync_NoJobOfTheTypeAtAll_ThrowsAskingWhetherItWasSaved()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();

        var error = await Should.ThrowAsync<InvalidOperationException>(() => server.JobRunner.RunNextAsync<UnitRequest>(ct));

        error.Message.ShouldContain("SaveChangesAsync");
    }

    [TimedFact]
    public async Task RunNextAsync_JobInAQueueNoWorkerGroupDrains_ThrowsAndLeavesItEnqueued()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new UnitRequest(), "nobody-drains-this");
        await publisher.SaveChangesAsync(ct);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => server.JobRunner.RunNextAsync<UnitRequest>(ct));

        error.Message.ShouldContain("1 Enqueued in queue 'nobody-drains-this'");
        (await StateOf(jobId)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RunNextAsync_CompletedJob_WritesItsCountersAndLogRows()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new UnitRequest());
        await publisher.SaveChangesAsync(ct);

        await server.JobRunner.RunNextAsync<UnitRequest>(ct);

        await using var ctx = Fixture.CreateContext();
        var events = await ctx.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .Select(x => x.EventType)
            .ToListAsync(ct);
        events.ShouldContain(JobLogEventTypes.Processing);
        events.ShouldContain(JobLogEventTypes.Completed);
        var succeeded = await ctx.Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key == "stats:succeeded")
            .SumAsync(x => x.Value, ct);
        succeeded.ShouldBe(1);
    }

    private Task<WarpTestServer> StartAsync(Action<IServiceCollection>? configureServices = null) =>
        WarpTestServer.StartAsync(
            Fixture,
            configure: null,
            services =>
            {
                configureServices?.Invoke(services);
                services.RemoveWarpHostedServices();
            });

    private async Task<State> StateOf(Guid jobId)
    {
        await using var ctx = Fixture.CreateContext();

        return await ctx.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .Select(x => x.CurrentState)
            .SingleAsync(Xunit.TestContext.Current.CancellationToken);
    }
}
