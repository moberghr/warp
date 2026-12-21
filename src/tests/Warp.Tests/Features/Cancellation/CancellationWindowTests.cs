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
    [InlineData(PinnedEnding.RunAgain, 0, true)]
    [InlineData(PinnedEnding.RunAgain, 0, false)]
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

    // Rule 8.5: a cancel only stops the job running again. An attempt that would run again ends Failed with the
    // reason cancelled instead; one that failed for good keeps its own failure.
    [TimedTheory]
    [InlineData(PinnedEnding.Throw, 3, true)]
    [InlineData(PinnedEnding.Throw, 3, false)]
    [InlineData(PinnedEnding.RequeueNow, 0, true)]
    [InlineData(PinnedEnding.RequeueNow, 0, false)]
    [InlineData(PinnedEnding.RescheduleLater, 0, true)]
    [InlineData(PinnedEnding.RescheduleLater, 0, false)]
    [InlineData(PinnedEnding.RunAgain, 0, true)]
    [InlineData(PinnedEnding.RunAgain, 0, false)]
    public async Task GivenJobCancelledWhileRunning_WhenItsAttemptAsksToRunAgain_ThenItEndsFailedAsCancelled(PinnedEnding ending, int maxRetries, bool useDispatcher)
    {
        var started = DateTime.UtcNow;
        var (job, logs, totals) = await CancelWhileRunningAsync(ending, maxRetries, useDispatcher);

        job.CurrentState.ShouldBe(State.Failed);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        job.RunId.ShouldBeNull();
        job.ExpireAt.ShouldBeNull();
        job.ScheduleTime.ShouldBeLessThan(started.AddMinutes(30));
        job.HandlerType.ShouldNotBeNull();
        MetadataSerializer.Deserialize(job.Metadata).ShouldNotContainKey("RetriedTimes");

        // The cancel's own row, and beside it the failed attempt's row with its exception, as on the delete path.
        var threw = ending == PinnedEnding.Throw;
        var events = logs.ConvertAll(x => x.EventType);
        events.Count(x => string.Equals(x, "Failed", StringComparison.Ordinal)).ShouldBe(threw ? 2 : 1);
        events.ShouldNotContain("Scheduled");
        events.ShouldNotContain("Enqueued");
        logs.Count(x => string.Equals(x.Message, "Job was cancelled by user and marked failed; it is not retried", StringComparison.Ordinal)).ShouldBe(1);
        logs.Count(x => x.Exception != null).ShouldBe(threw ? 1 : 0);

        totals["stats:failed"].ShouldBe(1);
        totals["stats:failed-cancelled"].ShouldBe(1);
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:requeued", StringComparison.Ordinal));
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:retried-jobs", StringComparison.Ordinal));
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:deleted", StringComparison.Ordinal));
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenJobCancelledWhileRunning_WhenItsAttemptFailsWithNoRetryLeft_ThenItKeepsItsOwnFailure(bool useDispatcher)
    {
        var (job, logs, totals) = await CancelWhileRunningAsync(PinnedEnding.Throw, maxRetries: 0, useDispatcher);

        job.CurrentState.ShouldBe(State.Failed);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        job.RunId.ShouldBeNull();
        logs.Count(x => string.Equals(x.EventType, "Failed", StringComparison.Ordinal)).ShouldBe(1);
        logs.Count(x => x.Exception != null).ShouldBe(1);
        totals["stats:failed"].ShouldBe(1);
        totals.Keys.ShouldNotContain("stats:failed-cancelled");
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenJobCancelledWhileRunning_WhenItsHandlerCompletes_ThenItStaysCompleted(bool useDispatcher)
    {
        var (job, logs, totals) = await CancelWhileRunningAsync(PinnedEnding.Complete, maxRetries: 3, useDispatcher);

        job.CurrentState.ShouldBe(State.Completed);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        logs.Count(x => string.Equals(x.EventType, "Completed", StringComparison.Ordinal)).ShouldBe(1);
        totals["stats:succeeded"].ShouldBe(1);
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:failed", StringComparison.Ordinal));
    }

    // A refused write is sent again as a deletion, but not when the row was refused because stale recovery had
    // taken the job back and another claim holds it: that run's row, deleted or not, is not this attempt's to end.
    [TimedTheory]
    [InlineData(PinnedEnding.Throw, false, true)]
    [InlineData(PinnedEnding.Throw, false, false)]
    [InlineData(PinnedEnding.Throw, true, true)]
    [InlineData(PinnedEnding.Throw, true, false)]
    [InlineData(PinnedEnding.RequeueNow, false, true)]
    [InlineData(PinnedEnding.RequeueNow, false, false)]
    [InlineData(PinnedEnding.RequeueNow, true, true)]
    [InlineData(PinnedEnding.RequeueNow, true, false)]
    public async Task GivenJobClaimedAgainWhileRunning_WhenTheOldAttemptFailsOrAsksToRunAgain_ThenItsWriteIsDiscarded(PinnedEnding ending, bool newRunDeleted, bool useDispatcher)
    {
        var newRun = Guid.NewGuid();
        var mode = newRunDeleted ? CancellationMode.Graceful : CancellationMode.None;
        var (job, logs, totals) = await RunPinnedAsync(
            ending,
            maxRetries: 3,
            useDispatcher,
            async (_, jobId) =>
            {
                await using var context = Fixture.CreateContext();
                await context.Set<Job>()
                    .Where(x => x.Id == jobId)
                    .ExecuteUpdateAsync(x => x
                        .SetProperty(p => p.RunId, newRun)
                        .SetProperty(p => p.CancellationMode, mode));
            },
            rowMoves: false);

        job.CurrentState.ShouldBe(State.Processing);
        job.RunId.ShouldBe(newRun);
        job.CancellationMode.ShouldBe(mode);

        string[] endings = ["Failed", "Cancelled", "Deleted", "Scheduled", "Enqueued"];
        logs.ShouldNotContain(x => endings.Contains(x.EventType));

        // Only the job that ran after it was counted.
        totals["stats:succeeded"].ShouldBe(1);
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:deleted", StringComparison.Ordinal));
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:failed", StringComparison.Ordinal));
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:requeued", StringComparison.Ordinal));
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:retried-jobs", StringComparison.Ordinal));
    }

    private Task<(Job Job, List<JobLog> Logs, Dictionary<string, long> Totals)> DeleteWhileRunningAsync(PinnedEnding ending, int maxRetries, bool useDispatcher) =>
        RunPinnedAsync(ending, maxRetries, useDispatcher, (server, jobId) => server.CreateCommandService().DeleteJob(jobId), rowMoves: true);

    private Task<(Job Job, List<JobLog> Logs, Dictionary<string, long> Totals)> CancelWhileRunningAsync(PinnedEnding ending, int maxRetries, bool useDispatcher) =>
        RunPinnedAsync(ending, maxRetries, useDispatcher, (server, jobId) => server.CreateCommandService().CancelJob(jobId), rowMoves: true);

    private async Task<(Job Job, List<JobLog> Logs, Dictionary<string, long> Totals)> RunPinnedAsync(
        PinnedEnding ending,
        int maxRetries,
        bool useDispatcher,
        Func<WarpTestServer, Guid, Task> whileRunning,
        bool rowMoves)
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

            await whileRunning(server, jobId);
            barrier.CanFinish.Release();

            if (rowMoves)
            {
                await WarpTestServer.WaitUntil(
                    "The attempt's finalization",
                    async () => (await server.GetJob(jobId)).CurrentState != State.Processing,
                    TimeSpan.FromSeconds(5),
                    ct);
            }
            else
            {
                // One worker: the next job completes only after the attempt's write was made, or handed to the
                // flusher, which the host's stop waits for.
                var next = await publisher.Enqueue(new UnitRequest());
                await publisher.SaveChangesAsync(ct);
                await server.WaitForJobState(next, State.Completed);
            }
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
