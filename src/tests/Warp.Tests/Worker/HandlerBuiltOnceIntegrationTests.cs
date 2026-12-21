using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Concurrency;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Helper;
using Warp.Core.Retry;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Worker;

// An attempt whose row names no handler (a plain job's first attempt, a requeue that clears the type) learns the
// handler type from the host's JobHandlerTypes. Only the first attempt of a job type in a host builds an extra
// instance to learn it; every later one builds only the instance that runs. Before the cache each such attempt built
// two. Each case runs in single-worker and in dispatcher mode, which keep separate copies of the execute path.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class HandlerBuiltOnceIntegrationTestsBase : IntegrationTestBase
{
    protected HandlerBuiltOnceIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTwoJobsOfOneTypeRunOneAfterTheOther_WhenRun_ThenOnlyTheFirstBuildsAnExtraHandler(bool useDispatcher)
    {
        CountedBuildCommand.Reset();
        await using var server = await StartAsync(useDispatcher, null);

        var first = await RunAsync(server, new CountedBuildRequest(), new JobParameters(), State.Completed);
        CountedBuildCommand.Constructed.ShouldBe(2);
        var second = await RunAsync(server, new CountedBuildRequest(), new JobParameters(), State.Completed);

        CountedBuildCommand.Constructed.ShouldBe(3);
        (await server.GetJob(first)).HandlerType.ShouldBe(typeof(CountedBuildCommand).AssemblyQualifiedName);
        (await server.GetJob(second)).HandlerType.ShouldBe(typeof(CountedBuildCommand).AssemblyQualifiedName);
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAJobABehaviourRefuses_WhenRunAfterTheFirstOfItsType_ThenOnlyTheDispatchBuildsItsHandler(bool useDispatcher)
    {
        CountedBuildCommand.Reset();
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher, barrier);
        await RunAsync(server, new CountedBuildRequest(), new JobParameters(), State.Completed);
        var holder = server.CreatePublisher();
        await holder.Enqueue(new BarrierRequest(), new JobParameters().WithMutex("built-once"));
        await holder.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        await barrier.Running.WaitAsync(Xunit.TestContext.Current.CancellationToken);

        // The mutex is held, so the concurrency behaviour deletes this one without running its handler. The generated
        // dispatch still builds the handler before the pipeline; only the extra instance is gone.
        await RunAsync(server, new CountedBuildRequest(), new JobParameters().WithMutex("built-once"), State.Deleted);

        var constructed = CountedBuildCommand.Constructed;
        barrier.CanFinish.Release();
        await server.WaitForCompletion();

        constructed.ShouldBe(3);
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenARetryThatClearsTheHandlerType_WhenTheJobRunsAgain_ThenTheRetryBuildsOneHandler(bool useDispatcher)
    {
        CountedRetryCommand.Reset(failures: 1);
        await using var server = await StartAsync(useDispatcher, null);

        var jobId = await RunAsync(server, new CountedRetryRequest(), new JobParameters().WithRetry(1, [0]), State.Completed);

        // First attempt: the extra instance that learns the type and the one that runs; the retry: the one that runs.
        CountedRetryCommand.Constructed.ShouldBe(3);
        (await server.GetJob(jobId)).HandlerType.ShouldBe(typeof(CountedRetryCommand).AssemblyQualifiedName);
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAJobTypeNothingHandles_WhenRun_ThenItFailsSayingNoHandlerIsRegistered(bool useDispatcher)
    {
        await using var server = await StartAsync(useDispatcher, null);

        var jobId = await RunAsync(server, new HandlerlessRequest(), new JobParameters(), State.Failed);

        var logs = await server.GetJobLogs(jobId);
        logs.ShouldContain(x => string.Equals(x.EventType, "Failed", StringComparison.Ordinal)
            && x.Message == $"No handler registered for {nameof(HandlerlessRequest)}");
    }

    private static async Task<Guid> RunAsync<T>(WarpTestServer server, T job, JobParameters parameters, State ending)
        where T : class, IJob
    {
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(job, parameters);
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        await server.WaitForJobState(jobId, ending);

        return jobId;
    }

    private Task<WarpTestServer> StartAsync(bool useDispatcher, BarrierSignal? barrier) =>
        WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = useDispatcher;
                cfg.WorkerCount = 2;
                if (barrier != null)
                {
                    cfg.Services.AddSingleton(barrier);
                }
            });
}
