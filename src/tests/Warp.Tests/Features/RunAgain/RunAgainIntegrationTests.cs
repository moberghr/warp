using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Helper;
using Warp.Core.Logging;
using Warp.Core.Retry;
using Warp.Core.RunAgain;
using Warp.Core.Timeout;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Features.RunAgain;

// Every case runs in both worker modes: the outcome travels the reschedule path each mode composes on its own
// (rule 8.33). A pending cancel or delete over a run-again is covered by CancellationWindowTests (PinnedEnding.RunAgain).
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class RunAgainIntegrationTestsBase : IntegrationTestBase
{
    protected RunAgainIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAgainIn_TwiceThenCompletes_SameRowCompletesWithTheRunsCounted(bool useDispatcher)
    {
        var (job, logs, totals) = await RunAsync(useDispatcher, new RunAgainUntilRequest { Times = 2 }, State.Completed);

        job.CurrentState.ShouldBe(State.Completed);
        Metadata(job).RunAgainCount.ShouldBe(2);
        MetadataSerializer.Deserialize(job.Metadata).ShouldNotContainKey("RetriedTimes");

        // One row, three runs; each run-again went back through Scheduled, so activation announced it (rule 2.8).
        logs.Count(x => string.Equals(x.EventType, "Processing", StringComparison.Ordinal)).ShouldBe(3);
        logs.Count(x => string.Equals(x.EventType, "Scheduled", StringComparison.Ordinal)).ShouldBe(2);
        (await Fixture.CreateContext().Set<Job>().CountAsync(Xunit.TestContext.Current.CancellationToken)).ShouldBe(1);

        totals["stats:requeued"].ShouldBe(2);
        totals["stats:requeued-run-again"].ShouldBe(2);
        totals["stats:succeeded"].ShouldBe(1);
        totals.Keys.ShouldNotContain(x => x.StartsWith("stats:failed", StringComparison.Ordinal));
        totals.Keys.ShouldNotContain("stats:requeued-retry");
        totals.Keys.ShouldNotContain("stats:retried-jobs");
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAgainIn_PastItsLimit_EndsFailedWithItsOwnReason(bool useDispatcher)
    {
        var (job, logs, totals) = await RunAsync(useDispatcher, new RunAgainForeverRequest(), State.Failed);

        job.CurrentState.ShouldBe(State.Failed);
        job.ExpireAt.ShouldBeNull();
        Metadata(job).RunAgainCount.ShouldBe(2);
        Metadata(job).RunAgainMaxRuns.ShouldBe(2);
        logs.Count(x => string.Equals(x.EventType, "Processing", StringComparison.Ordinal)).ShouldBe(3);

        totals["stats:requeued-run-again"].ShouldBe(2);
        totals["stats:failed"].ShouldBe(1);
        totals["stats:failed-run-again-limit"].ShouldBe(1);
        totals.Keys.ShouldNotContain("stats:succeeded");
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAgainIn_ThenThrows_RetryDecidesAndBothCountsStaySeparate(bool useDispatcher)
    {
        var (job, _, totals) = await RunAsync(useDispatcher, new ThrowThenRunAgainRequest(), State.Completed);

        job.CurrentState.ShouldBe(State.Completed);
        Metadata(job).RunAgainCount.ShouldBe(1);
        Convert.ToInt32(MetadataSerializer.Deserialize(job.Metadata)["RetriedTimes"], System.Globalization.CultureInfo.InvariantCulture).ShouldBe(1);

        totals["stats:requeued-retry"].ShouldBe(1);
        totals["stats:requeued-run-again"].ShouldBe(1);
        totals["stats:requeued"].ShouldBe(2);
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAgainIn_RoutedMessageChild_KeepsHandlerTypeAndCompletes(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await WarpTestServer.StartAsync(Fixture, cfg => cfg.UseDispatcher = useDispatcher);
        var publisher = server.CreatePublisher();
        var messageId = await publisher.Publish(new RunAgainOnceMessage());
        await publisher.SaveChangesAsync(ct);

        await WarpTestServer.WaitUntil(
            "The routed child's completion",
            async () => await Fixture.CreateContext().Set<Job>()
                .Where(x => x.ParentJobId == messageId)
                .Where(x => x.CurrentState == State.Completed)
                .AnyAsync(ct),
            TimeSpan.FromSeconds(8),
            ct);

        var child = await Fixture.CreateContext().Set<Job>()
            .AsNoTracking()
            .Where(x => x.ParentJobId == messageId)
            .SingleAsync(ct);
        child.HandlerType.ShouldNotBeNull();
        child.HandlerType.ShouldContain(nameof(RunAgainOnceMessageHandler));
        Metadata(child).RunAgainCount.ShouldBe(1);
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAgainIn_PastItsLimit_OnlyTheFailedRunsSpanIsAnError(bool useDispatcher)
    {
        // A returned Failed outcome is a failure on the span too (JobAttempt, shared by both modes); the runs that
        // asked to run again keep the status they had.
        var ct = Xunit.TestContext.Current.CancellationToken;
        using var harness = new ActivityListenerHarness();

        await using var server = await WarpTestServer.StartAsync(Fixture, cfg => cfg.UseDispatcher = useDispatcher);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new RunAgainForeverRequest());
        await publisher.SaveChangesAsync(ct);

        var id = jobId.ToString();
        bool OfJob(Activity x) => string.Equals(x.GetTagItem(WarpTelemetryAttributes.MessagingMessageId)?.ToString(), id, StringComparison.Ordinal);
        var spans = await harness.WaitForAsync("process default", x => x.Count(OfJob) >= 3, ct);
        var runs = spans
            .Where(OfJob)
            .OrderBy(x => x.StartTimeUtc)
            .ToList();

        runs.Count.ShouldBe(3);
        runs[0].Status.ShouldBe(ActivityStatusCode.Unset);
        runs[1].Status.ShouldBe(ActivityStatusCode.Unset);
        runs[2].Status.ShouldBe(ActivityStatusCode.Error);
        runs[2].GetTagItem(WarpTelemetryAttributes.WarpJobStatus).ShouldBe("failed");
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAgainIn_PastATotalDeleteDeadline_EndsDeletedAsTimedOut(bool useDispatcher)
    {
        // The handler never looks at its token; the deadline still stops it running again.
        var (job, _, totals) = await RunAsync(useDispatcher, new RunAgainForeverRequest(), State.Deleted, TotalDeadline(TimeoutMode.Delete, -60));

        Metadata(job).RunAgainCount.ShouldBe(0);
        totals.GetValueOrDefault("stats:deleted-timeout").ShouldBe(1);
        totals.ShouldNotContainKey("stats:requeued-run-again");
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAgainIn_PastATotalFailDeadline_EndsWithTheTimeoutFailure(bool useDispatcher)
    {
        var (job, _, totals) = await RunAsync(useDispatcher, new RunAgainForeverRequest(), State.Failed, TotalDeadline(TimeoutMode.Fail, -60));

        Metadata(job).RunAgainCount.ShouldBe(0);
        job.ExpireAt.ShouldBeNull();
        totals.ShouldNotContainKey("stats:requeued-run-again");
        totals.ShouldNotContainKey("stats:failed-run-again-limit");
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAgainIn_BeforeATotalDeadline_StillRunsAgain(bool useDispatcher)
    {
        // Runs again up to its limit of 2, as it does without a timeout.
        var (job, _, totals) = await RunAsync(useDispatcher, new RunAgainForeverRequest(), State.Failed, TotalDeadline(TimeoutMode.Delete, 3600));

        Metadata(job).RunAgainCount.ShouldBe(2);
        totals.GetValueOrDefault("stats:requeued-run-again").ShouldBe(2);
        totals.GetValueOrDefault("stats:failed-run-again-limit").ShouldBe(1);
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAgainIn_AtItsLimitPastATotalDeleteDeadline_EndsDeletedAsTimedOut(bool useDispatcher)
    {
        // The limit is 2 ([RunAgainLimit(2)]) and the job arrives having run again twice.
        var parameters = TotalDeadline(TimeoutMode.Delete, -60).Configure<IRunAgainMetadata>(x => x.RunAgainCount = 2);

        var (job, _, totals) = await RunAsync(useDispatcher, new RunAgainForeverRequest(), State.Deleted, parameters);

        Metadata(job).RunAgainCount.ShouldBe(2);
        totals.GetValueOrDefault("stats:deleted-timeout").ShouldBe(1);
        totals.ShouldNotContainKey("stats:failed-run-again-limit");
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAgainIn_AtItsLimitPastATotalFailDeadline_EndsWithTheTimeoutFailure(bool useDispatcher)
    {
        var parameters = TotalDeadline(TimeoutMode.Fail, -60).Configure<IRunAgainMetadata>(x => x.RunAgainCount = 2);

        var (job, _, totals) = await RunAsync(useDispatcher, new RunAgainForeverRequest(), State.Failed, parameters);

        Metadata(job).RunAgainCount.ShouldBe(2);
        totals.GetValueOrDefault("stats:failed").ShouldBe(1);
        totals.ShouldNotContainKey("stats:failed-run-again-limit");
    }

    private static JobParameters TotalDeadline(TimeoutMode mode, int secondsFromNow) =>
        new JobParameters()
            .Configure<ITimeoutMetadata>(x =>
            {
                x.TimeoutSeconds = 30;
                x.TimeoutScope = TimeoutScope.Total;
                x.TimeoutMode = mode;
                x.TimeoutDeadlineUtc = DateTime.UtcNow.AddSeconds(secondsFromNow);
            })
            .Configure<IRetryMetadata>(x => x.MaxRetries = 0);

    private static IRunAgainMetadata Metadata(Job job) =>
        new JobContext { Metadata = MetadataSerializer.Deserialize(job.Metadata) }.GetMetadata<IRunAgainMetadata>();

    private async Task<(Job Job, List<JobLog> Logs, Dictionary<string, long> Totals)> RunAsync<TRequest>(bool useDispatcher, TRequest request, State expected, JobParameters? parameters = null)
        where TRequest : class, IJob
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        Guid jobId;

        // Stopped before anything is read: a graceful stop writes the buffered counters.
        await using (var server = await WarpTestServer.StartAsync(Fixture, cfg => cfg.UseDispatcher = useDispatcher))
        {
            var publisher = server.CreatePublisher();
            jobId = parameters is null ? await publisher.Enqueue(request) : await publisher.Enqueue(request, parameters);
            await publisher.SaveChangesAsync(ct);
            await server.WaitForJobState(jobId, expected, timeout: TimeSpan.FromSeconds(8));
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
        var totals = counters
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Sum(y => (long)y.Value), StringComparer.Ordinal);

        return (job, logs, totals);
    }
}
