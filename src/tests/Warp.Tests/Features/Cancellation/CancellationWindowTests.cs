using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Helper;
using Warp.Core.Retry;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Features.Cancellation;

// #490: deleting a running job only marks its row; the handler's token is cancelled at the monitor's next
// renewal. An attempt that ended by itself in between was finalized as if nobody had deleted the job: a failed
// one was retried, a requeued one ran again. The check interval is far beyond the test, so the monitor can
// never be what cancels the handler: only the finalizing write can notice.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class CancellationWindowTestsBase : IntegrationTestBase
{
    protected CancellationWindowTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedTheory]
    [InlineData(PinnedEnding.Throw, 3, true)]
    [InlineData(PinnedEnding.Throw, 3, false)]
    [InlineData(PinnedEnding.Throw, 0, true)]
    [InlineData(PinnedEnding.Throw, 0, false)]
    [InlineData(PinnedEnding.ThrowTimeout, 3, true)]
    [InlineData(PinnedEnding.ThrowTimeout, 3, false)]
    [InlineData(PinnedEnding.RequeueNow, 0, true)]
    [InlineData(PinnedEnding.RequeueNow, 0, false)]
    [InlineData(PinnedEnding.RescheduleLater, 0, true)]
    [InlineData(PinnedEnding.RescheduleLater, 0, false)]
    public async Task GivenJobDeletedWhileRunning_WhenItsAttemptFailsOrAsksToRunAgain_ThenItEndsDeleted(PinnedEnding ending, int maxRetries, bool useDispatcher)
    {
        var started = DateTime.UtcNow;
        var (job, logs, totals) = await DeleteWhileRunningAsync(ending, maxRetries, useDispatcher);

        job.CurrentState.ShouldBe(State.Deleted);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        job.CurrentWorkerId.ShouldBeNull();
        job.LastKeepAlive.ShouldBeNull();
        job.RunId.ShouldBeNull();
        job.ExpireAt.ShouldNotBeNull();

        // Nothing of the next attempt that was not to be: not its time, its cleared handler, or a spent retry.
        job.ScheduleTime.ShouldBeLessThan(started.AddMinutes(30));
        job.HandlerType.ShouldNotBeNull();
        MetadataSerializer.Deserialize(job.Metadata).ShouldNotContainKey("RetriedTimes");

        var events = logs.ConvertAll(x => x.EventType);
        events.Count(x => string.Equals(x, "Cancelled", StringComparison.Ordinal)).ShouldBe(1);
        events.Count(x => string.Equals(x, "Processing", StringComparison.Ordinal)).ShouldBe(1);
        events.ShouldNotContain("Scheduled");
        events.ShouldNotContain("Enqueued");

        // The exception is still on the job's log.
        var threw = ending is PinnedEnding.Throw or PinnedEnding.ThrowTimeout;
        logs.Count(x => x.Exception != null).ShouldBe(threw ? 1 : 0);

        totals["stats:deleted"].ShouldBe(1);
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:requeued", StringComparison.Ordinal));
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:retried-jobs", StringComparison.Ordinal));
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:failed", StringComparison.Ordinal));
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:succeeded", StringComparison.Ordinal));
        totals.Keys.ShouldNotContain(x => x.StartsWith("jobstat", StringComparison.Ordinal));
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenJobDeletedWhileRunning_WhenItsHandlerCompletes_ThenItStaysCompleted(bool useDispatcher)
    {
        var (job, logs, totals) = await DeleteWhileRunningAsync(PinnedEnding.Complete, maxRetries: 3, useDispatcher);

        job.CurrentState.ShouldBe(State.Completed);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        logs.Count(x => string.Equals(x.EventType, "Completed", StringComparison.Ordinal)).ShouldBe(1);
        logs.ShouldNotContain(x => x.EventType == "Cancelled");
        totals["stats:succeeded"].ShouldBe(1);
        totals.Keys.ShouldNotContain("stats:deleted");
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenJobDeletedWhileRunning_WhenATimeoutDeletesIt_ThenItKeepsTheTimeoutsReason(bool useDispatcher)
    {
        var (job, logs, totals) = await DeleteWhileRunningAsync(PinnedEnding.DeleteByTimeout, maxRetries: 3, useDispatcher);

        job.CurrentState.ShouldBe(State.Deleted);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        logs.Count(x => string.Equals(x.EventType, "Deleted", StringComparison.Ordinal)).ShouldBe(1);
        totals["stats:deleted"].ShouldBe(1);
        totals["stats:deleted-timeout"].ShouldBe(1);
    }

    private async Task<(Job Job, List<JobLog> Logs, Dictionary<string, long> Totals)> DeleteWhileRunningAsync(PinnedEnding ending, int maxRetries, bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        Guid jobId;

        // Stopped before anything is read: a graceful stop writes the buffered counters.
        await using (var server = await WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = useDispatcher;
                cfg.WorkerCount = 1;
                cfg.CompletionFlushInterval = TimeSpan.FromMilliseconds(50);
                cfg.CancellationCheckInterval = TimeSpan.FromMinutes(10);
                cfg.InvisibilityTimeout = TimeSpan.FromHours(1);
                cfg.Services.AddSingleton(barrier);
            }))
        {
            // An hour's delay: a retry that should not have been scheduled stays visible as Scheduled.
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new PinnedEndingRequest { Ending = ending }, new JobParameters().WithRetry(maxRetries, [3600]));
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue();

            await server.CreateCommandService().DeleteJob(jobId);
            barrier.CanFinish.Release();

            await WarpTestServer.WaitUntil(
                "The attempt's finalization",
                async () => (await server.GetJob(jobId)).CurrentState != State.Processing,
                TimeSpan.FromSeconds(5),
                ct);
        }

        await using var context = Fixture.CreateContext();
        var job = await context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .SingleAsync(ct);
        var logs = await context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .ToListAsync(ct);
        var counters = await context.Set<Counter>()
            .AsNoTracking()
            .ToListAsync(ct);

        // The publish logs the job's creation under an event of its own, not "Enqueued".
        var totals = counters
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Sum(y => (long)y.Value), StringComparer.Ordinal);

        return (job, logs, totals);
    }
}
