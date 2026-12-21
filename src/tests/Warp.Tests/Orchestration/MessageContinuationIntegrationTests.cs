using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Orchestration;

// A batch continuing a message runs once every handler job of the message's fan-out has ended: the
// "all done" hook of a message (#562), through the same Orchestrator path as a batch's continuation.
[GenerateDatabaseTests]
public abstract class MessageContinuationIntegrationTestsBase : IntegrationTestBase
{
    protected MessageContinuationIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedFact]
    public async Task ContinueBatchWith_MessageWithOneHandlerStillRunning_WaitsAndRunsAfterEveryHandler()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await WarpTestServer.StartAsync(Fixture, cfg => cfg.Services.AddSingleton(barrier));

        var publisher = server.CreatePublisher();
        var messageId = await publisher.Publish(new FanInMessage());
        await publisher.SaveChangesAsync(ct);

        var batchPublisher = server.CreateBatchPublisher();
        var continuationId = await batchPublisher.ContinueBatchWith(new List<UnitRequest> { new() }, messageId);
        await batchPublisher.SaveChangesAsync(ct);

        // One handler is pinned, the other has completed: the fan-out is half done.
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue();
        await WarpTestServer.WaitUntil(
            "the quick handler's job completed",
            async () => await Fixture.CreateContext().Set<Job>()
                .Where(x => x.ParentJobId == messageId)
                .Where(x => x.Kind == JobKind.Job)
                .CountAsync(x => x.CurrentState == State.Completed, ct) == 1,
            ct: ct);

        var waiting = await Fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == continuationId || x.ParentJobId == continuationId)
            .Select(x => x.CurrentState)
            .ToListAsync(ct);
        waiting.Count.ShouldBe(2);
        waiting.ShouldAllBe(x => x == State.Awaiting);

        barrier.CanFinish.Release();
        await server.WaitForCompletion();

        var ctx = Fixture.CreateContext();
        var message = await ctx.Set<Job>().FirstAsync(x => x.Id == messageId, ct);
        message.CurrentState.ShouldBe(State.Completed);
        var handlerJobs = await ctx.Set<Job>()
            .Where(x => x.ParentJobId == messageId)
            .Where(x => x.Kind == JobKind.Job)
            .Select(x => x.CurrentState)
            .ToListAsync(ct);
        handlerJobs.Count.ShouldBe(2);
        handlerJobs.ShouldAllBe(x => x == State.Completed);
        var continuation = await ctx.Set<Job>()
            .Where(x => x.Id == continuationId || x.ParentJobId == continuationId)
            .Select(x => x.CurrentState)
            .ToListAsync(ct);
        continuation.ShouldAllBe(x => x == State.Completed);
    }

    [TimedFact]
    public async Task ContinueBatchWith_MessageWithOneHandler_RunsAfterItCompletes()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await WarpTestServer.StartAsync(Fixture);

        var publisher = server.CreatePublisher();
        var messageId = await publisher.Publish(new SingleHandlerMessage());
        await publisher.SaveChangesAsync(ct);

        var batchPublisher = server.CreateBatchPublisher();
        var continuationId = await batchPublisher.ContinueBatchWith(new List<UnitRequest> { new() }, messageId);
        await batchPublisher.SaveChangesAsync(ct);

        await server.WaitForCompletion();

        var ctx = Fixture.CreateContext();
        var message = await ctx.Set<Job>().FirstAsync(x => x.Id == messageId, ct);
        message.CurrentState.ShouldBe(State.Completed);
        var handlerJobs = await ctx.Set<Job>()
            .Where(x => x.ParentJobId == messageId)
            .Where(x => x.Kind == JobKind.Job)
            .Select(x => x.CurrentState)
            .ToListAsync(ct);
        handlerJobs.ShouldBe([State.Completed]);
        var continuation = await ctx.Set<Job>()
            .Where(x => x.Id == continuationId || x.ParentJobId == continuationId)
            .Select(x => x.CurrentState)
            .ToListAsync(ct);
        continuation.Count.ShouldBe(2);
        continuation.ShouldAllBe(x => x == State.Completed);
    }

    // The options passed to ContinueBatchWith are the continuation batch's own rule for what waits on IT; they
    // do not change when it is released. A message has none, so a failed handler holds the continuation either way.
    [TimedTheory]
    [InlineData(ContinuationOptions.OnlyOnSucceeded)]
    [InlineData(ContinuationOptions.OnAnyFinishedState)]
    public async Task ContinueBatchWith_MessageWithAFailedHandler_MessageFailsAndContinuationStaysAwaiting(ContinuationOptions options)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await WarpTestServer.StartAsync(Fixture);

        var publisher = server.CreatePublisher();
        var messageId = await publisher.Publish(new FanInFailingMessage());
        await publisher.SaveChangesAsync(ct);

        var batchPublisher = server.CreateBatchPublisher();
        var continuationId = await batchPublisher.ContinueBatchWith(new List<UnitRequest> { new() }, messageId, options: options);
        await batchPublisher.SaveChangesAsync(ct);

        // The pass that writes Failed on the message looks at its continuations in the same transaction,
        // so once Failed is visible that decision has been made.
        await server.WaitForJobState(messageId, State.Failed);

        var ctx = Fixture.CreateContext();
        var handlerJobs = await ctx.Set<Job>()
            .Where(x => x.ParentJobId == messageId)
            .Where(x => x.Kind == JobKind.Job)
            .Select(x => x.CurrentState)
            .ToListAsync(ct);
        handlerJobs.Count.ShouldBe(2);
        handlerJobs.ShouldContain(State.Failed);
        handlerJobs.ShouldContain(State.Completed);
        var continuation = await ctx.Set<Job>()
            .Where(x => x.Id == continuationId || x.ParentJobId == continuationId)
            .Select(x => x.CurrentState)
            .ToListAsync(ct);
        continuation.Count.ShouldBe(2);
        continuation.ShouldAllBe(x => x == State.Awaiting);
    }
}
