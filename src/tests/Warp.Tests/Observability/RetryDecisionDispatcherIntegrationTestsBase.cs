using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Helper;
using Warp.Core.Retry;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Observability;

/// <summary>
/// Dispatcher-mode half of the retry-decision stat guard. <c>WarpDispatcherWorker</c>'s <c>CompletionBatch</c>
/// composes finalization separately from <c>WarpWorkerService</c> (§8.33 lockstep); the single-worker half lives
/// in <see cref="OutcomeMetricsTestsBase"/>. A <c>Fail</c> decision must end the job on its first attempt —
/// with the test server's budget of one retry — and write <c>stats:failed-non-retryable</c>, not exhausted.
/// </summary>
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class RetryDecisionDispatcherIntegrationTestsBase : IntegrationTestBase
{
    private readonly string _queue = $"retry-decision-dispatch-{Guid.NewGuid():N}";

    protected RetryDecisionDispatcherIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedFact]
    public async Task GivenDispatcherMode_WhenDecisionIsFail_ThenJobFailsOnFirstAttemptAsNonRetryable()
    {
        // Arrange
        await using var server = await WarpTestServer.StartAsync(Fixture, config =>
        {
            config.UseDispatcher = true;
            config.Queues = [_queue];
            config.WorkerCount = 2;
            config.CompletionBatchSize = 10;
            config.CompletionFlushInterval = TimeSpan.FromMilliseconds(50);

            // Options configure actions accumulate: the test server's own AddRetry (budget 1, delay 1s) sets the
            // schedule, this adds the decision without registering the behaviour a second time.
            config.Services.Configure<RetryOptions>(x => x.Decide = _ => RetryDecision.Fail);
        });

        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new ThrowExceptionRequest(), new JobParameters { Queue = _queue });
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        await server.WaitForJobState(jobId, State.Failed);

        // Assert — the increment is handed to the buffer right after the completion batch commits, so poll the
        // flushed rows rather than assuming the buffer is already populated when the state flips.
        await WarpTestServer.WaitUntil("stats:failed-non-retryable counted", async () =>
        {
            await server.FlushCountersAsync(Xunit.TestContext.Current.CancellationToken);

            return await SumAsync("stats:failed-non-retryable") == 1;
        });

        (await SumAsync("stats:failed-retry-exhausted")).ShouldBe(0);
        (await SumAsync("stats:requeued-retry")).ShouldBe(0);

        var job = await server.GetJob(jobId);
        var meta = job.Metadata is null ? [] : MetadataSerializer.Deserialize(job.Metadata);
        meta.ContainsKey("RetriedTimes").ShouldBeFalse("a declined retry spends no budget");
    }

    // The running server's CounterAggregator may fold Counter rows into Statistic at any moment, so a
    // lifetime total is the sum of both tables.
    private async Task<long> SumAsync(string key)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var pending = await Fixture.CreateContext()
            .Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key == key)
            .SumAsync(x => x.Value, ct);
        var folded = await Fixture.CreateContext()
            .Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key == key)
            .SumAsync(x => x.Value, ct);

        return pending + folded;
    }
}
