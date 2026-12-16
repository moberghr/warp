using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;
using Warp.Worker;

namespace Warp.Tests.Worker;

[GenerateDatabaseTests]
public abstract class ProgressReportingDispatcherIntegrationTestsBase : IntegrationTestBase
{
    protected ProgressReportingDispatcherIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static void ConfigureDispatcher(WarpServerBuilder<TestContext> config)
    {
        config.UseDispatcher = true;
        config.WorkerCount = 2;
        config.CompletionBatchSize = 10;
        config.CompletionFlushInterval = TimeSpan.FromMilliseconds(50);

        // No monitor tick, so the progress rows ride the batched completion (rule 6.14).
        config.LogFlushInterval = TimeSpan.FromMinutes(1);
        config.CancellationCheckInterval = TimeSpan.FromMinutes(1);
    }

    [TimedFact]
    public async Task GivenDispatcherMode_WhenHandlerReportsProgress_ThenProgressRowsArePersistedViaBatchedCompletion()
    {
        await using var server = await WarpTestServer.StartAsync(Fixture, ConfigureDispatcher);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new MultiBarProgressRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        await server.WaitForCompletion(TimeSpan.FromSeconds(20));

        var ctx = Fixture.CreateContext();
        var progressRows = await ctx.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .Where(x => x.EventType == "Progress")
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);

        progressRows.Select(x => x.Name).ToHashSet(StringComparer.Ordinal).ShouldBe(["download", "process", "upload"], ignoreOrder: true);
        progressRows.Single(x => string.Equals(x.Name, "download", StringComparison.Ordinal)).Value.ShouldBe((short)100);
        progressRows.Single(x => string.Equals(x.Name, "process", StringComparison.Ordinal)).Value.ShouldBe((short)50);
        progressRows.Single(x => string.Equals(x.Name, "upload", StringComparison.Ordinal)).Value.ShouldBe((short)10);
    }

    [TimedFact]
    public async Task GivenDispatcherMode_WhenJobClaimed_ThenQueueWaitCounterIsWritten()
    {
        await using var server = await WarpTestServer.StartAsync(Fixture, ConfigureDispatcher);
        var publisher = server.CreatePublisher();
        await publisher.Enqueue(new MultiBarProgressRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        await server.WaitForCompletion(TimeSpan.FromSeconds(20));

        // The dispatcher claims via WarpDispatcherWorker.MarkWorkerOwnership — a separate hot-path copy of the
        // queue-wait write from WarpWorkerService. Assert it fired end-to-end in dispatcher mode (§8.26).
        await server.FlushCountersAsync(Xunit.TestContext.Current.CancellationToken);

        var ctx = Fixture.CreateContext();
        var waitCount = await ctx.Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith("qwait:"))
            .Where(x => x.Key.EndsWith(":count"))
            .SumAsync(x => x.Value, Xunit.TestContext.Current.CancellationToken);

        waitCount.ShouldBeGreaterThanOrEqualTo(1);
    }
}
