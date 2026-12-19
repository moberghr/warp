using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.ErrorGrouping;

/// <summary>
/// End-to-end guard for §8.29 in DISPATCHER mode (<c>UseDispatcher = true</c>). The dispatcher worker
/// (<c>WarpDispatcherWorker</c>) has its own hot-path completion copy separate from <c>WarpWorkerService</c>;
/// a regression once left it NOT feeding the error-grouping inbox, so failed jobs produced no
/// <see cref="ErrorGroup"/>. This boots a real dispatcher-mode server, fails a job, drives the
/// <see cref="ErrorGroupAggregator{TContext}"/> once, and asserts the issue was created AND the inbox drained —
/// proving the dispatcher path fed the <see cref="ErrorOccurrence"/> inbox and the aggregator grouped it.
/// </summary>
[GenerateDatabaseTests]
public abstract class ErrorGroupDispatcherIntegrationTestsBase : IntegrationTestBase
{
    protected ErrorGroupDispatcherIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static void ConfigureDispatcher(WarpServerBuilder<TestContext> config)
    {
        config.UseDispatcher = true;
        config.WorkerCount = 2;
        config.CompletionBatchSize = 10;
        config.CompletionFlushInterval = TimeSpan.FromMilliseconds(50);

        // Keep error grouping ENABLED (non-null ⇒ the dispatcher feeds the inbox on failure — the path under
        // test), but push the aggregator's auto-loop far out so it can't race the explicit RunServerTaskOnceAsync
        // drive below. The loop still fires once at startup against an empty inbox; the next auto-run is 5 min
        // away, well past this test.
        config.ErrorGroupingInterval = TimeSpan.FromMinutes(5);
    }

    [TimedFact]
    public async Task GivenDispatcherMode_WhenJobFails_ThenErrorGroupIsCreatedAndInboxDrained()
    {
        // Arrange — dispatcher-mode server; enqueue a handler that throws deterministically.
        await using var server = await WarpTestServer.StartAsync(Fixture, ConfigureDispatcher);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new ThrowExceptionRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // The default test-server retry is MaxRetries=1 (1s delay), so the job fails, retries once, then lands
        // terminal Failed. Every caught attempt exception feeds the inbox in the same batch completion, so once
        // the terminal state is committed the ErrorOccurrence rows are committed too.
        await server.WaitForJobState(jobId, State.Failed, TimeSpan.FromSeconds(15));

        // Act — drive the ErrorGroupAggregator once (its auto-loop is pushed out to 5 min so this is the only
        // drain that matters). This folds the dispatcher-written inbox rows into a durable issue.
        await server.RunServerTaskOnceAsync<ErrorGroupAggregator<TestContext>>(Xunit.TestContext.Current.CancellationToken);

        // Assert — a Job-source issue exists for the thrown exception, and the inbox was fully drained.
        var ctx = Fixture.CreateContext();
        var group = (await ctx.Set<ErrorGroup>()
                .AsNoTracking()
                .Where(x => x.Source == ErrorSource.Job)
                .ToListAsync(Xunit.TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

        // MaxRetries=1 ⇒ the job runs twice (attempt + one retry) before terminal Failed, and §8.29 counts
        // EVERY caught attempt (retry + terminal), so exactly 2 occurrences fold into this one issue. Both are
        // committed by the time WaitForJobState(Failed) returns (terminal state and its inbox rows commit
        // together), so the drive above sees both — assert the exact retry+terminal semantics, not >= 1.
        group.Count.ShouldBe(2);
        group.ExceptionType.ShouldBe("System.NotImplementedException");

        var inboxRemaining = await ctx.Set<ErrorOccurrence>()
            .AsNoTracking()
            .CountAsync(Xunit.TestContext.Current.CancellationToken);
        inboxRemaining.ShouldBe(0);
    }

    // The occurrence row a failed attempt writes in the batch completion (CompletionBatch) names its job, and the aggregator carries it into
    // the issue's recent samples (both attempts: the first failure and the failed retry).
    [TimedFact]
    public async Task GivenDispatcherMode_WhenJobFails_ThenEachOccurrenceAndRecentSampleCarriesTheJobId()
    {
        await using var server = await WarpTestServer.StartAsync(Fixture, ConfigureDispatcher);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new ThrowExceptionRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        await server.WaitForJobState(jobId, State.Failed, TimeSpan.FromSeconds(15));

        var inbox = await Fixture.CreateContext().Set<ErrorOccurrence>()
            .AsNoTracking()
            .Select(x => x.JobId)
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);

        // The aggregator's startup pass may already have drained a row: whatever is left names the job, and the
        // samples below (which only the rows can have fed) prove both attempts' rows did.
        inbox.ShouldAllBe(x => x == jobId);

        await server.RunServerTaskOnceAsync<ErrorGroupAggregator<TestContext>>(Xunit.TestContext.Current.CancellationToken);

        var group = (await Fixture.CreateContext().Set<ErrorGroup>()
                .AsNoTracking()
                .Where(x => x.Source == ErrorSource.Job)
                .ToListAsync(Xunit.TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();
        using var doc = JsonDocument.Parse(group.RecentSamples!);
        doc.RootElement.EnumerateArray().Select(x => x.GetProperty("jobId").GetGuid()).ShouldBe([jobId, jobId]);
    }
}
