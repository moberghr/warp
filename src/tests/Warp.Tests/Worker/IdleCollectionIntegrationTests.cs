using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;
using Warp.Worker.Services;

namespace Warp.Tests.Worker;

// CollectWhenIdleAfter on a running server: the worker hosts hand their groups' monitors to the idle collection,
// so a job that ran is followed by one collection once the server is idle. Both worker modes, which build their
// monitors separately. The idle collection's own rules are in IdleCollectionTests.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class IdleCollectionIntegrationTestsBase : IntegrationTestBase
{
    protected IdleCollectionIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenCollectWhenIdleAfter_WhenAJobRanAndTheServerTurnsIdle_ThenItCollects(bool useDispatcher)
    {
        var jobId = Guid.NewGuid();
        await InsertJob(jobId);
        var collector = new SignallingCollector();
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = useDispatcher;
                cfg.WorkerCount = 1;
                cfg.CollectWhenIdleAfter = TimeSpan.FromMilliseconds(1);
            },
            services => services.AddSingleton<IHeapCollector>(collector));

        await server.WaitForJobState(jobId, State.Completed, TimeSpan.FromSeconds(5));
        var collected = await collector.Collected.Task.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken);

        collected.ShouldBeTrue();
    }

    private async Task InsertJob(Guid jobId)
    {
        var now = DateTime.UtcNow;
        var context = Fixture.CreateContext();
        context.Set<Job>().Add(
            new Job
            {
                Id = jobId,
                Kind = JobKind.Job,
                CurrentState = State.Enqueued,
                Type = typeof(UnitRequest).AssemblyQualifiedName!,
                HandlerType = typeof(UnitCommand).AssemblyQualifiedName,
                Message = "{\"Value\":\"x\"}",
                CreateTime = now,
                ScheduleTime = now,
                Queue = "default",
            });
        await context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
    }

    private sealed class SignallingCollector : IHeapCollector
    {
        public TaskCompletionSource<bool> Collected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HeapCollection Collect()
        {
            Collected.TrySetResult(true);

            return new HeapCollection(2, 1, 4, 3);
        }
    }
}
