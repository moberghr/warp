using Shouldly;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Worker;

// A job runs only when its stored type is a job or a message (and a stored handler type is a handler). Any
// other type fails the job as a name that does not resolve does, before the payload is read. Each case runs
// in single-worker and in dispatcher mode, which keep separate copies of the execute path.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class JobTypeCheckIntegrationTestsBase : IntegrationTestBase
{
    private const string UnknownName = "Warp.Tests.NoSuchType, Warp.Tests";

    protected JobTypeCheckIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAStoredTypeThatIsNotAJob_WhenClaimed_ThenItFailsAsAnUnknownTypeWithoutReadingThePayload(bool useDispatcher)
    {
        var probeId = Guid.NewGuid();
        var unknownId = Guid.NewGuid();
        await InsertJobs(
            (probeId, typeof(JobTypeCheckProbe).AssemblyQualifiedName!, null),
            (unknownId, UnknownName, null));
        await using var server = await StartAsync(useDispatcher);

        await server.WaitForJobState(probeId, State.Failed, TimeSpan.FromSeconds(5));
        await server.WaitForJobState(unknownId, State.Failed, TimeSpan.FromSeconds(5));

        JobTypeCheckProbe.Constructed.ShouldBe(0);
        var probeFailure = await FailureMessage(server, probeId);
        var unknownFailure = await FailureMessage(server, unknownId);
        probeFailure.ShouldBe($"Unknown type {typeof(JobTypeCheckProbe).AssemblyQualifiedName}");
        unknownFailure.ShouldBe($"Unknown type {UnknownName}");
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAStoredHandlerTypeThatIsNotAHandler_WhenClaimed_ThenItFailsAsAnUnknownHandlerType(bool useDispatcher)
    {
        var handlerName = typeof(JobTypeCheckProbe).AssemblyQualifiedName!;
        var jobId = Guid.NewGuid();
        await InsertJobs((jobId, typeof(UnitRequest).AssemblyQualifiedName!, handlerName));
        await using var server = await StartAsync(useDispatcher);

        await server.WaitForJobState(jobId, State.Failed, TimeSpan.FromSeconds(5));

        (await FailureMessage(server, jobId)).ShouldBe($"Unknown handler type {handlerName}");
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAStoredJobTypeAndHandlerType_WhenClaimed_ThenItCompletes(bool useDispatcher)
    {
        var jobId = Guid.NewGuid();
        await InsertJobs((jobId, typeof(UnitRequest).AssemblyQualifiedName!, typeof(UnitCommand).AssemblyQualifiedName));
        await using var server = await StartAsync(useDispatcher);

        await server.WaitForJobState(jobId, State.Completed, TimeSpan.FromSeconds(5));

        (await server.GetJob(jobId)).HandlerType.ShouldBe(typeof(UnitCommand).AssemblyQualifiedName);
    }

    private static async Task<string?> FailureMessage(WarpTestServer server, Guid jobId)
    {
        var logs = await server.GetJobLogs(jobId);

        return logs
            .Where(x => string.Equals(x.EventType, "Failed", StringComparison.Ordinal))
            .Select(x => x.Message)
            .FirstOrDefault();
    }

    // Rows go in before the server starts, in one save, so the test does not wait on a write behind its startup.
    private async Task InsertJobs(params (Guid Id, string Type, string? HandlerType)[] jobs)
    {
        var now = DateTime.UtcNow;
        var context = Fixture.CreateContext();
        context.Set<Job>().AddRange(jobs.Select(x =>
            new Job
            {
                Id = x.Id,
                Kind = JobKind.Job,
                CurrentState = State.Enqueued,
                Type = x.Type,
                HandlerType = x.HandlerType,
                Message = "{\"Value\":\"x\"}",
                CreateTime = now,
                ScheduleTime = now,
                Queue = "default",
            }));
        await context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
    }

    private Task<WarpTestServer> StartAsync(bool useDispatcher) =>
        WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = useDispatcher;
                cfg.WorkerCount = 2;
            });
}
