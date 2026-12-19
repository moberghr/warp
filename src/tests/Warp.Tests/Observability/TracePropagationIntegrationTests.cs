using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Observability;

[GenerateDatabaseTests]
public abstract class TracePropagationIntegrationTestsBase : IntegrationTestBase
{
    protected TracePropagationIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedFact]
    public async Task GivenJobThatSpawnsChild_ThenChildHasSpawnedByJobId()
    {
        // Arrange
        await using var server = await WarpTestServer.StartAsync(Fixture);
        var publisher = server.CreatePublisher();
        var parentId = await publisher.Enqueue(new SpawnChildJobRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        await server.WaitForCompletion();

        // Assert
        var ctx = Fixture.CreateContext();
        var parent = await ctx.Set<Job>().FirstAsync(j => j.Id == parentId, Xunit.TestContext.Current.CancellationToken);
        parent.CurrentState.ShouldBe(State.Completed);

        var child = await ctx.Set<Job>()
            .FirstAsync(j => j.SpawnedByJobId == parentId, Xunit.TestContext.Current.CancellationToken);
        child.SpawnedByJobId.ShouldBe(parentId);
        child.CurrentState.ShouldBe(State.Completed);
    }

    [TimedFact]
    public async Task GivenJobThatSpawnsBatch_ThenBatchJobsHaveTraceId()
    {
        // Arrange
        await using var server = await WarpTestServer.StartAsync(Fixture);
        var publisher = server.CreatePublisher();
        var parentId = await publisher.Enqueue(new SpawnBatchRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        await server.WaitForCompletion();

        // Assert
        var ctx = Fixture.CreateContext();
        var parent = await ctx.Set<Job>().FirstAsync(j => j.Id == parentId, Xunit.TestContext.Current.CancellationToken);
        parent.TraceId.ShouldNotBeNull();
        var traceId = parent.TraceId!.Value;

        // The batch job (Batch kind) spawned by the handler
        var batchJob = await ctx.Set<Job>()
            .FirstAsync(j => j.Kind == JobKind.Batch && j.SpawnedByJobId == parentId, Xunit.TestContext.Current.CancellationToken);
        batchJob.TraceId.ShouldBe(traceId);

        // Child jobs of the batch should also share the trace
        var batchChildren = await ctx.Set<Job>()
            .Where(j => j.ParentJobId == batchJob.Id && j.Kind == JobKind.Job)
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
        batchChildren.Count.ShouldBeGreaterThan(0);
        batchChildren.ShouldAllBe(j => j.TraceId == traceId);
    }

    [TimedFact]
    public async Task GivenJobThatSpawnsBatch_ThenBatchJobsHaveSpawnedByJobId()
    {
        // Arrange
        await using var server = await WarpTestServer.StartAsync(Fixture);
        var publisher = server.CreatePublisher();
        var parentId = await publisher.Enqueue(new SpawnBatchRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        await server.WaitForCompletion();

        // Assert
        var ctx = Fixture.CreateContext();

        // The batch job spawned by the parent handler
        var batchJob = await ctx.Set<Job>()
            .FirstAsync(j => j.Kind == JobKind.Batch && j.SpawnedByJobId == parentId, Xunit.TestContext.Current.CancellationToken);
        batchJob.SpawnedByJobId.ShouldBe(parentId);
    }

    [TimedFact]
    public async Task GivenJobThatSpawnsBatch_ThenItsDetailListsEveryJobItSpawned()
    {
        // The detail narrows the spawned read to the spawner's trace (TraceId index); what a real handler spawns
        // must all be in it, the same rows as reading by SpawnedByJobId alone.
        await using var server = await WarpTestServer.StartAsync(Fixture);
        var publisher = server.CreatePublisher();
        var parentId = await publisher.Enqueue(new SpawnBatchRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        await server.WaitForCompletion();

        var spawnedIds = await Fixture.CreateContext().Set<Job>()
            .Where(j => j.SpawnedByJobId == parentId)
            .OrderBy(j => j.CreateTime)
            .Select(j => j.Id)
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
        spawnedIds.Count.ShouldBeGreaterThan(1);

        var detail = await new JobQueryService<TestContext>(Fixture.CreateContext(), TimeProvider.System).GetJobDetailById(parentId);

        detail.ShouldNotBeNull();
        detail.SpawnedJobCount.ShouldBe(spawnedIds.Count);
        detail.SpawnedJobs.Select(x => x.Id).ShouldBe(spawnedIds, ignoreOrder: true);
    }
}
