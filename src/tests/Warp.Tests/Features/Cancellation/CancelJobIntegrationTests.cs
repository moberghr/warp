using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Warp.Core.CircuitBreaker;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Features.Cancellation;

// #477. Cancel and Delete are two requests on a running job (rule 8.5): both stop the handler, Cancel leaves
// the job Failed (reason Cancelled) and Delete leaves it Deleted. Neither attempt is retried, whatever the
// handler throws once its token is cancelled: "was this attempt cancelled?" is answered by the token, not
// by the exception's type. Every test server here has the global retry policy of WarpTestServer (one retry
// after a second), which is the budget a cancelled attempt must not spend.
//
// Each case runs with useDispatcher true (the default mode) and false: single-worker mode keeps its own
// copy of the cancelled arm in WarpWorkerService, so it is set explicitly to cover that copy (rule 8.33).
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class CancelJobIntegrationTestsBase : IntegrationTestBase
{
    protected CancelJobIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task GivenRunningJob_WhenCancelled_ThenItFailsAsCancelledAndIsNotRetried(bool useDispatcher, bool handlerWrapsTheCancellation)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher, barrier);
        var jobId = await EnqueueAsync(server, handlerWrapsTheCancellation, ct);
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");

        await server.CreateCommandService().CancelJob(jobId);

        await WaitForStateAsync(server, jobId, State.Failed, barrier);

        var job = await server.GetJob(jobId);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        job.CurrentWorkerId.ShouldBeNull();
        job.LastKeepAlive.ShouldBeNull();
        job.RunId.ShouldBeNull();

        // Rule 8.2: a failed job never expires.
        job.ExpireAt.ShouldBeNull();
        RetriedTimes(job).ShouldBe(0);

        var logs = await server.GetJobLogs(jobId);
        logs.Count(x => string.Equals(x.EventType, "CancellationRequested", StringComparison.Ordinal)).ShouldBe(1);
        var failed = logs.Single(x => string.Equals(x.EventType, "Failed", StringComparison.Ordinal));
        failed.Message.ShouldBe("Job was cancelled by user and marked failed; it is not retried");
        failed.Level.ShouldBe("Warning");
        failed.Exception.ShouldBeNull();
        failed.WorkerId.ShouldNotBeNull();
        ShouldNotHaveBeenRetried(logs);
        logs.ShouldNotContain(x => string.Equals(x.EventType, "Cancelled", StringComparison.Ordinal));

        // An operator stopping a job is not an error of the handler: no issue is raised for it.
        (await CountErrorOccurrencesAsync(ct)).ShouldBe(0);
    }

    [TimedTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task GivenRunningJob_WhenDeleted_ThenItIsDeletedAndNotRetried(bool useDispatcher, bool handlerWrapsTheCancellation)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher, barrier);
        var jobId = await EnqueueAsync(server, handlerWrapsTheCancellation, ct);
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");

        await server.CreateCommandService().DeleteJob(jobId);

        await WaitForStateAsync(server, jobId, State.Deleted, barrier);

        var job = await server.GetJob(jobId);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        job.CurrentWorkerId.ShouldBeNull();
        job.ExpireAt.ShouldNotBeNull();
        RetriedTimes(job).ShouldBe(0);

        var logs = await server.GetJobLogs(jobId);
        logs.Count(x => string.Equals(x.EventType, "Cancelled", StringComparison.Ordinal)).ShouldBe(1);
        logs.ShouldNotContain(x => string.Equals(x.EventType, "Failed", StringComparison.Ordinal));
        ShouldNotHaveBeenRetried(logs);
        (await CountErrorOccurrencesAsync(ct)).ShouldBe(0);
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenHandlerThatIgnoresCancellation_WhenCancelledAndItFinishesItsWork_ThenJobIsCompleted(bool useDispatcher)
    {
        // Rule 8.5: the work happened, so the job is Completed, and the request does not outlive it on the row.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher, barrier);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new IgnoresCancellationRequest());
        await publisher.SaveChangesAsync(ct);

        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");

            await server.CreateCommandService().CancelJob(jobId);
            (await server.GetJob(jobId)).CancellationMode.ShouldBe(CancellationMode.GracefulFail);
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        await server.WaitForJobLog(jobId, "Completed");

        var job = await server.GetJob(jobId);
        job.CurrentState.ShouldBe(State.Completed);
        job.CancellationMode.ShouldBe(CancellationMode.None);

        var logs = await server.GetJobLogs(jobId);
        logs.ShouldNotContain(x => string.Equals(x.EventType, "Failed", StringComparison.Ordinal));
    }

    // The handler ignored the cancel and returned, so what fails after it is the worker's own error: the job is
    // Failed with that exception, not with the cancel's reason.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenHandlerThatIgnoresCancellation_WhenSomethingFailsAfterItReturned_ThenTheJobFailsWithThatError(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher, barrier);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new FailsAfterReturningRequest());
        await publisher.SaveChangesAsync(ct);

        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
            await server.CreateCommandService().CancelJob(jobId);
            await server.WaitForJobState(jobId, State.Failed);
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        (await server.GetJob(jobId)).CancellationMode.ShouldBe(CancellationMode.None);
        var failed = (await server.GetJobLogs(jobId)).Single(x => string.Equals(x.EventType, "Failed", StringComparison.Ordinal));
        failed.Exception.ShouldNotBeNull().ShouldContain(ThrowsOnDispose.Message);
    }

    // Rule 8.5: the worker stopped the handler for a cancel, and a delete replaced it before the job was written.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenACancelTheWorkerAlreadyRead_WhenTheJobIsThenDeleted_ThenItEndsDeleted(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher, barrier);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new CancelledThenPinnedRequest());
        await publisher.SaveChangesAsync(ct);

        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
            await server.CreateCommandService().CancelJob(jobId);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler was never cancelled");
            await server.CreateCommandService().DeleteJob(jobId);
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        await server.WaitForJobState(jobId, State.Deleted);

        var job = await server.GetJob(jobId);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        job.RunId.ShouldBeNull();
        job.ExpireAt.ShouldNotBeNull();

        // The delete's final row stands in for the cancel's, not beside it.
        var logs = await server.GetJobLogs(jobId);
        logs.Count(x => string.Equals(x.EventType, "Cancelled", StringComparison.Ordinal)).ShouldBe(1);
        logs.ShouldNotContain(x => string.Equals(x.EventType, "Failed", StringComparison.Ordinal));
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenACancelledJob_WhenRequeued_ThenItRunsAgainAndCompletes(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher, barrier);
        var jobId = await EnqueueAsync(server, handlerWrapsTheCancellation: true, ct);
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
        await server.CreateCommandService().CancelJob(jobId);
        await WaitForStateAsync(server, jobId, State.Failed, barrier);

        // A command service of its own: the one that cancelled still tracks the row as Processing.
        await server.CreateCommandService().RequeueJob(jobId);

        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the requeued job never ran");
        barrier.CanFinish.Release();
        await server.WaitForJobState(jobId, State.Completed);
        (await server.GetJob(jobId)).CancellationMode.ShouldBe(CancellationMode.None);
    }

    // The host stopping is not a cancel: the job's token is cancelled only for a user's cancel or delete, so a
    // handler that observes its token is left running, nothing is finalized, and the row stays Processing for
    // StaleJobRecovery to requeue. A stop that cancelled the token would end the job here, as cancelled or failed.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenHandlerThatObservesItsToken_WhenTheServerStops_ThenItIsNotCancelledAndTheJobStaysProcessing(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        var server = await WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = useDispatcher;
                cfg.WorkerCount = 1;
            },
            services =>
            {
                services.AddSingleton(barrier);
                services.Configure<HostOptions>(x => x.ShutdownTimeout = TimeSpan.FromMilliseconds(500));
            });

        Guid jobId;
        try
        {
            jobId = await EnqueueAsync(server, handlerWrapsTheCancellation: true, ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
        }
        finally
        {
            await server.DisposeAsync();
        }

        try
        {
            await using var ctx = Fixture.CreateContext();
            var job = await ctx.Set<Job>()
                .AsNoTracking()
                .Where(x => x.Id == jobId)
                .SingleAsync(ct);
            job.CurrentState.ShouldBe(State.Processing);

            var terminal = await ctx.Set<JobLog>()
                .AsNoTracking()
                .Where(x => x.JobId == jobId)
                .Where(x => x.EventType == "Completed" || x.EventType == "Failed" || x.EventType == "Cancelled")
                .CountAsync(ct);
            terminal.ShouldBe(0);
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        // When the handler returns, its worker still finalizes the job (the host is gone). Wait for that, so
        // it cannot write while the next test resets the database.
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");
    }

    // If the cancelled attempt were retried after all, the next attempt would wait on the barrier and hold
    // the server's shutdown: let it through, so the test fails on its assertion and nothing else with it.
    private static async Task WaitForStateAsync(WarpTestServer server, Guid jobId, State state, BarrierSignal barrier)
    {
        try
        {
            await server.WaitForJobState(jobId, state);
        }
        catch
        {
            barrier.CanFinish.Release(4);
            throw;
        }
    }

    private static async Task<Guid> EnqueueAsync(WarpTestServer server, bool handlerWrapsTheCancellation, CancellationToken ct)
    {
        // BarrierCommand lets the OperationCanceledException of its wait out; WrapsCancellationCommand
        // reports it as an InvalidOperationException with the cancellation inside.
        var publisher = server.CreatePublisher();
        var jobId = handlerWrapsTheCancellation
            ? await publisher.Enqueue(new WrapsCancellationRequest())
            : await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(ct);

        return jobId;
    }

    private static int RetriedTimes(Job job) =>
        job.Metadata is { } metadata && MetadataSerializer.Deserialize(metadata).TryGetValue("RetriedTimes", out var retried)
            ? Convert.ToInt32(retried, System.Globalization.CultureInfo.InvariantCulture)
            : 0;

    // A retry writes a "Scheduled" (or, with no delay, "Enqueued") row saying when the next attempt runs.
    private static void ShouldNotHaveBeenRetried(List<JobLog> logs)
    {
        logs.ShouldNotContain(x => string.Equals(x.EventType, "Scheduled", StringComparison.Ordinal));
        logs.ShouldNotContain(x => x.Message.StartsWith("Retry scheduled", StringComparison.Ordinal));
    }

    private async Task<int> CountErrorOccurrencesAsync(CancellationToken ct)
    {
        await using var ctx = Fixture.CreateContext();

        return await ctx.Set<ErrorOccurrence>().CountAsync(ct);
    }

    private Task<WarpTestServer> StartAsync(bool useDispatcher, BarrierSignal barrier) =>
        WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = useDispatcher;
                cfg.WorkerCount = 2;
                cfg.CompletionBatchSize = 10;
                cfg.CompletionFlushInterval = TimeSpan.FromMilliseconds(50);
            },
            services =>
            {
                services.AddSingleton(barrier);
                services.AddScoped<ThrowsOnDispose>();
                RemoveCircuitBreaker(services);
            });

    // WarpTestServer puts a circuit breaker between Retry and the handler. Before #477 the breaker recorded a
    // cancelled attempt as a failure, and that write, made with the cancelled token, threw an
    // OperationCanceledException of its own: Retry then saw the type it looked for, and the defect stayed
    // hidden. These servers have the issue's pipeline, a retry policy with no breaker under it.
    // WorkerPathLockstepTests runs the same handler with the breaker in place.
    private static void RemoveCircuitBreaker(IServiceCollection services)
    {
        var breakers = services
            .Where(x => x.ImplementationType == typeof(CircuitBreakerJobPipelineBehavior<,>)
                || x.ImplementationType == typeof(CircuitBreakerMessagePipelineBehavior<,>))
            .ToList();
        breakers.Count.ShouldBe(2);

        foreach (var breaker in breakers)
        {
            services.Remove(breaker);
        }
    }
}
