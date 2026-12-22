using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Helper;
using Warp.Core.Observability;
using Warp.Core.Retry;
using Warp.Core.Timeout;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Worker;

// The single worker (WarpWorkerService) and the dispatcher worker (WarpDispatcherWorker + CompletionBatch)
// keep separate copies of job finalization, and the two have drifted before: the dispatcher path missed
// the error-grouping inbox, and the single worker left CancellationMode on the row. The dispatcher copy
// has a second, quiet way to drift: CompletionBatch.MarkFinalizedColumns lists the columns it writes, so
// a field assigned at finalization and not added to that list is never persisted, with no error.
//
// Each case runs one job to rest in single-worker mode and again in dispatcher mode, then compares EVERY
// mapped column of the row, read from the EF model so a column added later is compared without touching
// this test. Values that differ between any two runs (ids, instants) are reduced to their shape.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract partial class WorkerPathLockstepTestsBase : IntegrationTestBase
{
    protected WorkerPathLockstepTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    public enum Scenario
    {
        Completed = 1,
        FailedAfterRetry = 2,
        Cancelled = 3,
        ParkedByOutcome = 4,
        CompletedWithOtelMetricsSink = 5,
        DeadlineMet = 6,
        DeadlineMissed = 7,
        RequeuedOnceByOutcome = 8,
        DeletedByOutcome = 9,
        CancelledAsFailed = 10,
        DeletedWhileWrappingItsCancellation = 11,
        CancelledThenFailed = 12,
        CancelledThenRequeued = 13,
        CancelPendingThenFailed = 14,
        CancelPendingThenRequeued = 15,
        CancelIgnoredThenFailedAfterReturning = 16,
        CancelReadThenDeletedThenFailed = 17,
        CancelReadThenDeletedThenRequeued = 18,
        CancelPendingThenDeletedThenFailed = 19,
        DeletePendingThenCancelledThenFailed = 20,
        CancelledThenDeletedBeforeTheWrite = 21,
        FailedFromARowThatHadAnExpiry = 22,
        CompletedAfterATransientWriteFailure = 23,
        TakenOverWhileRunning = 24,
        TakenOverThenHostStopped = 25,
        TakenOverThenCompleted = 26,
        TakenOverThenThrew = 27,
        CompletedAfterAnOutageLongerThanThreeRetries = 28,
    }

    // The request changing a SECOND time before the completion is saved (rule 8.5: a delete over a cancel makes
    // it a delete). Each ends Deleted in both modes.
    private static readonly Scenario[] SecondChange =
    [
        Scenario.CancelReadThenDeletedThenFailed,
        Scenario.CancelReadThenDeletedThenRequeued,
        Scenario.CancelPendingThenDeletedThenFailed,
        Scenario.DeletePendingThenCancelledThenFailed,
        Scenario.CancelledThenDeletedBeforeTheWrite,
    ];

    // Two full hosts run one after the other, and the failing case waits out a retry delay in each.
    [TimedTheory(30_000)]
    [InlineData(Scenario.Completed)]
    [InlineData(Scenario.FailedAfterRetry)]
    [InlineData(Scenario.Cancelled)]
    [InlineData(Scenario.ParkedByOutcome)]
    [InlineData(Scenario.CompletedWithOtelMetricsSink)]
    [InlineData(Scenario.DeadlineMet)]
    [InlineData(Scenario.DeadlineMissed)]
    [InlineData(Scenario.RequeuedOnceByOutcome)]
    [InlineData(Scenario.DeletedByOutcome)]
    [InlineData(Scenario.CancelledAsFailed)]
    [InlineData(Scenario.DeletedWhileWrappingItsCancellation)]
    [InlineData(Scenario.CancelledThenFailed)]
    [InlineData(Scenario.CancelledThenRequeued)]
    [InlineData(Scenario.CancelPendingThenFailed)]
    [InlineData(Scenario.CancelPendingThenRequeued)]
    [InlineData(Scenario.CancelIgnoredThenFailedAfterReturning)]
    [InlineData(Scenario.CancelReadThenDeletedThenFailed)]
    [InlineData(Scenario.CancelReadThenDeletedThenRequeued)]
    [InlineData(Scenario.CancelPendingThenDeletedThenFailed)]
    [InlineData(Scenario.DeletePendingThenCancelledThenFailed)]
    [InlineData(Scenario.CancelledThenDeletedBeforeTheWrite)]
    [InlineData(Scenario.FailedFromARowThatHadAnExpiry)]
    [InlineData(Scenario.CompletedAfterATransientWriteFailure)]
    [InlineData(Scenario.TakenOverWhileRunning)]
    [InlineData(Scenario.TakenOverThenHostStopped)]
    [InlineData(Scenario.TakenOverThenCompleted)]
    [InlineData(Scenario.TakenOverThenThrew)]
    [InlineData(Scenario.CompletedAfterAnOutageLongerThanThreeRetries)]
    public async Task FinalizedRow_IsTheSameInSingleWorkerAndDispatcherMode(Scenario scenario)
    {
        // On SQLite the single worker reads the mode inside its finalizing transaction, which holds the one write
        // lock, so no delete can commit between that read and its write: that interleaving does not exist there.
        // The dispatcher reads outside any transaction, so its half still runs and is checked against the
        // expectations below on its own.
        var singleWorkerInterleaves = Fixture is not SqliteClassFixture
            || scenario is not (Scenario.CancelReadThenDeletedThenFailed or Scenario.CancelReadThenDeletedThenRequeued);

        var dispatcher = await RunToRestAsync(scenario, useDispatcher: true);
        var single = singleWorkerInterleaves ? await RunToRestAsync(scenario, useDispatcher: false) : dispatcher;

        var differences = single.Keys
            .Union(dispatcher.Keys, StringComparer.Ordinal)
            .Where(x => !string.Equals(single.GetValueOrDefault(x), dispatcher.GetValueOrDefault(x), StringComparison.Ordinal))
            .Select(x => $"{x}: single worker = {single.GetValueOrDefault(x)}, dispatcher = {dispatcher.GetValueOrDefault(x)}")
            .ToList();

        differences.ShouldBeEmpty();

        // Two rows that agree because neither path wrote anything would pass the comparison, so the
        // cases that exist for a counter also check that it is there.
        var counted = single.Keys.Where(x => x.StartsWith("counter ", StringComparison.Ordinal)).ToList();
        switch (scenario)
        {
            case Scenario.CompletedWithOtelMetricsSink:
                counted.ShouldNotContain(x => x.StartsWith("counter jobstat", StringComparison.Ordinal));
                counted.ShouldNotContain(x => x.StartsWith("counter qwait", StringComparison.Ordinal));
                break;

            case Scenario.DeadlineMet:
                counted.ShouldContain(x => x.StartsWith("counter deadline:", StringComparison.Ordinal) && x.EndsWith(":count", StringComparison.Ordinal));
                counted.ShouldNotContain(x => x.StartsWith("counter deadline:", StringComparison.Ordinal) && x.EndsWith(":miss", StringComparison.Ordinal));
                break;

            case Scenario.DeadlineMissed:
                counted.ShouldContain(x => x.StartsWith("counter deadline:", StringComparison.Ordinal) && x.EndsWith(":miss", StringComparison.Ordinal));
                break;

            case Scenario.RequeuedOnceByOutcome:
                single["counter stats:requeued"].ShouldBe("1");
                single["counter stats:requeued-concurrency"].ShouldBe("1");
                single["counter stats:succeeded"].ShouldBe("1");
                break;

            case Scenario.DeletedByOutcome:
                single["counter stats:deleted"].ShouldBe("1");
                single["counter stats:deleted-ratelimit"].ShouldBe("1");
                break;

            case Scenario.CancelledAsFailed:
                // Rule 8.5: a cancel ends the job Failed with the cancelled reason, unretried, and counts as
                // the state total plus the reason. No execution sample: an operator stopping a job says
                // nothing about the handler's error rate.
                single[nameof(Job.CurrentState)].ShouldBe(nameof(State.Failed));
                single[nameof(Job.ExpireAt)].ShouldBe("null");
                single["counter stats:failed"].ShouldBe("1");
                single["counter stats:failed-cancelled"].ShouldBe("1");
                counted.ShouldNotContain("counter stats:retried-jobs");
                counted.ShouldNotContain(x => x.StartsWith("counter jobstat", StringComparison.Ordinal));
                break;

            case Scenario.DeletedWhileWrappingItsCancellation:
                single[nameof(Job.CurrentState)].ShouldBe(nameof(State.Deleted));
                single["counter stats:deleted"].ShouldBe("1");
                counted.ShouldNotContain("counter stats:failed");
                counted.ShouldNotContain("counter stats:retried-jobs");
                break;

            case Scenario.CancelledThenFailed:
            case Scenario.CancelledThenRequeued:
                // The deletion is what counts (#490), not the retry or requeue the attempt asked for.
                single[nameof(Job.CurrentState)].ShouldBe(nameof(State.Deleted));
                single["counter stats:deleted"].ShouldBe("1");
                counted.ShouldNotContain(x => x.StartsWith("counter stats:requeued", StringComparison.Ordinal));
                counted.ShouldNotContain(x => x.StartsWith("counter stats:retried-jobs", StringComparison.Ordinal));
                counted.ShouldNotContain(x => x.StartsWith("counter stats:failed", StringComparison.Ordinal));
                break;

            case Scenario.CancelPendingThenFailed:
            case Scenario.CancelPendingThenRequeued:
                // A cancel turns the retry or requeue into a failure with the cancelled reason (rule 8.5).
                single[nameof(Job.CurrentState)].ShouldBe(nameof(State.Failed));
                single[nameof(Job.ExpireAt)].ShouldBe("null");
                single["counter stats:failed"].ShouldBe("1");
                single["counter stats:failed-cancelled"].ShouldBe("1");
                counted.ShouldNotContain(x => x.StartsWith("counter stats:requeued", StringComparison.Ordinal));
                counted.ShouldNotContain(x => x.StartsWith("counter stats:retried-jobs", StringComparison.Ordinal));
                counted.ShouldNotContain(x => x.StartsWith("counter stats:deleted", StringComparison.Ordinal));
                break;

            case Scenario.CancelReadThenDeletedThenFailed:
            case Scenario.CancelReadThenDeletedThenRequeued:
            case Scenario.CancelPendingThenDeletedThenFailed:
            case Scenario.DeletePendingThenCancelledThenFailed:
            case Scenario.CancelledThenDeletedBeforeTheWrite:
                // The delete is the last request, so it is what counts: not the cancel it replaced, nor the
                // retry or requeue the attempt asked for.
                single[nameof(Job.CurrentState)].ShouldBe(nameof(State.Deleted));
                single[nameof(Job.CancellationMode)].ShouldBe(nameof(CancellationMode.None));
                single["counter stats:deleted"].ShouldBe("1");
                counted.ShouldNotContain(x => x.StartsWith("counter stats:failed", StringComparison.Ordinal));
                counted.ShouldNotContain(x => x.StartsWith("counter stats:requeued", StringComparison.Ordinal));
                counted.ShouldNotContain(x => x.StartsWith("counter stats:retried-jobs", StringComparison.Ordinal));
                break;

            case Scenario.FailedFromARowThatHadAnExpiry:
                // A failed job never expires (rule 8.2), whatever expiry the claimed row carried.
                single[nameof(Job.CurrentState)].ShouldBe(nameof(State.Failed));
                single[nameof(Job.ExpireAt)].ShouldBe("null");
                break;

            case Scenario.CompletedAfterATransientWriteFailure:
                // #547: the handler returned and the write that records it failed once, transiently. The write is
                // retried, in both modes, and the job ends Completed, counted once, never Failed.
                single[nameof(Job.CurrentState)].ShouldBe(nameof(State.Completed));
                single["counter stats:succeeded"].ShouldBe("1");
                counted.ShouldNotContain(x => x.StartsWith("counter stats:failed", StringComparison.Ordinal));
                break;

            case Scenario.CompletedAfterAnOutageLongerThanThreeRetries:
                // The completion write fails more times than the three retries every write gets, while the job's lease
                // holds: both modes keep retrying and the job ends Completed, counted once, never left for recovery.
                single[nameof(Job.CurrentState)].ShouldBe(nameof(State.Completed));
                single["counter stats:succeeded"].ShouldBe("1");
                counted.ShouldNotContain(x => x.StartsWith("counter stats:failed", StringComparison.Ordinal));
                break;

            case Scenario.TakenOverWhileRunning:
            case Scenario.TakenOverThenHostStopped:
            case Scenario.TakenOverThenCompleted:
            case Scenario.TakenOverThenThrew:
                // #576: the row was taken back and claimed by another run while the handler ran. The monitor stops the
                // handler and the attempt ends without a write: the row stays the other run's, with only its "Created"
                // row and the "Processing" row the monitor had already written, and nothing counted for the ending.
                single[nameof(Job.CurrentState)].ShouldBe(nameof(State.Processing));
                single["(job log events)"].ShouldBe("Created, Processing");
                counted.ShouldNotContain(x => x.StartsWith("counter stats:", StringComparison.Ordinal));
                counted.ShouldNotContain(x => x.StartsWith("counter jobstat", StringComparison.Ordinal));
                single["(error occurrences)"].ShouldBe("0");
                break;

            case Scenario.CancelIgnoredThenFailedAfterReturning:
                // The handler returned: the error after it is the worker's, not part of the cancellation.
                single[nameof(Job.CurrentState)].ShouldBe(nameof(State.Failed));
                single["counter stats:failed"].ShouldBe("1");
                counted.ShouldNotContain("counter stats:failed-cancelled");
                break;

            default:
                counted.ShouldContain(x => x.StartsWith("counter stats:", StringComparison.Ordinal));
                break;
        }
    }

    private async Task<Dictionary<string, string>> RunToRestAsync(Scenario scenario, bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await Fixture.ResetAsync();
        Guid jobId;
        var barrier = new BarrierSignal();
        var deleteAfterRead = new DeleteAfterTheModeRead(Fixture);
        var writeFailsOnce = new CompletionWriteFailsOnce();
        var outage = new CompletionWriteFailsOnce(OutageFailures);
        WarpTestServer? stopped = null;

        // The host is stopped before anything is read: a graceful stop flushes the in-memory counter
        // buffer, so the counters below are complete rather than whatever a timer had written so far. It also
        // waits for the running-job monitor's last save, which holds the "Processing" row of a job that
        // outlived a tick (rule 6.14).
        await using (var server = await WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = useDispatcher;
                cfg.WorkerCount = 2;
                cfg.CompletionBatchSize = 10;
                cfg.CompletionFlushInterval = TimeSpan.FromMilliseconds(50);
                cfg.AddTimeout();
                cfg.Services.AddSingleton(barrier);
                if (scenario is Scenario.CancelledThenFailed or Scenario.CancelledThenRequeued or Scenario.CancelPendingThenFailed or Scenario.CancelPendingThenRequeued
                    || (SecondChange.Contains(scenario) && scenario != Scenario.CancelledThenDeletedBeforeTheWrite))
                {
                    // Far beyond the test: the monitor must not be what cancels the handler.
                    cfg.CancellationCheckInterval = TimeSpan.FromMinutes(10);
                    cfg.InvisibilityTimeout = TimeSpan.FromHours(1);
                }

                if (scenario == Scenario.CompletedWithOtelMetricsSink)
                {
                    cfg.JobMetricsSink = RecordingSink.Otel;
                }
            },
            services =>
            {
                services.AddSingleton(barrier);
                services.AddScoped<ThrowsOnDispose>();
                services.AddServerContextInterceptor(deleteAfterRead);
                if (scenario == Scenario.CompletedAfterATransientWriteFailure)
                {
                    services.AddServerContextInterceptor(writeFailsOnce);
                }

                if (scenario == Scenario.CompletedAfterAnOutageLongerThanThreeRetries)
                {
                    // The single worker's write is an EF save, the dispatcher's the provider's completion statement.
                    services.AddServerContextInterceptor(outage);
                    var queries = services.Last(x => x.ServiceType == typeof(IWarpSqlQueries<TestContext>));
                    services.Remove(queries);
                    services.Add(new ServiceDescriptor(
                        typeof(IWarpSqlQueries<TestContext>),
                        x => CompletionStatementFails.Wrap((IWarpSqlQueries<TestContext>)Resolve(queries, x), outage.Fail),
                        queries.Lifetime));
                }

                if (scenario == Scenario.TakenOverThenHostStopped)
                {
                    // The stop gives up on the held handler: by then every worker's token has fired.
                    services.Configure<HostOptions>(x => x.ShutdownTimeout = TimeSpan.FromMilliseconds(500));
                }
            }))
        {
            jobId = await RunScenarioAsync(server, scenario, barrier, deleteAfterRead, ct);
            stopped = server;
        }

        if (scenario == Scenario.TakenOverThenHostStopped)
        {
            // #576: the handler throws only now, its host token cancelled as well as its job token; the attempt must
            // still take the early exit, in both modes.
            barrier.CanFinish.Release();
            (await stopped.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the held worker did not finish");
        }

        if (scenario == Scenario.CompletedAfterAnOutageLongerThanThreeRetries)
        {
            outage.Failures.ShouldBe(OutageFailures, "the completion write did not fail as often as the outage lasts");
        }

        if (scenario == Scenario.CompletedAfterATransientWriteFailure && !useDispatcher)
        {
            // Two rows that agree because the fault never landed would pass the comparison.
            writeFailsOnce.Fired.ShouldBeTrue("the single worker's completion write did not fail");
        }

        if (scenario is Scenario.CancelReadThenDeletedThenFailed or Scenario.CancelReadThenDeletedThenRequeued)
        {
            deleteAfterRead.Fired.ShouldBeTrue("the delete did not land between the worker's read of the cancel and its write");
        }

        await using var ctx = Fixture.CreateContext();
        var job = await ctx.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .SingleAsync(ct);

        var future = DateTime.UtcNow.AddHours(1);
        var row = ctx.Entry(job).Properties.ToDictionary(
            x => x.Metadata.Name,
            x => Shape(x.Metadata.Name, x.CurrentValue, future),
            StringComparer.Ordinal);

        // The logs each path wrote for the job, as a sorted list of event types.
        var events = await ctx.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .Select(x => x.EventType)
            .ToListAsync(ct);
        row["(job log events)"] = string.Join(", ", events.Order(StringComparer.Ordinal));

        // Rule 8.33: an error occurrence is part of the ending both modes compose (#576: a stray one is what a stopping
        // host caused for a taken-over attempt). ErrorGroupAggregator drains the inbox on its own timer, its first pass
        // at startup included, so the inbox alone depends on when it ran: the occurrences it folded are counted too
        // (the database is reset before each mode runs, and it folds in one transaction).
        if (scenario is Scenario.TakenOverWhileRunning or Scenario.TakenOverThenHostStopped or Scenario.TakenOverThenCompleted or Scenario.TakenOverThenThrew)
        {
            var inbox = await ctx.Set<ErrorOccurrence>()
                .AsNoTracking()
                .Where(x => x.JobId == jobId)
                .CountAsync(ct);
            var folded = await ctx.Set<ErrorGroup>()
                .AsNoTracking()
                .Where(x => x.Source == ErrorSource.Job)
                .SumAsync(x => x.Count, ct);
            row["(error occurrences)"] = (inbox + folded).ToString(CultureInfo.InvariantCulture);
        }

        // What each path counted. Pending Counter rows and folded Statistic rows are one total.
        var counters = await ctx.Set<Counter>()
            .AsNoTracking()
            .Select(x => new { x.Key, Value = (long)x.Value })
            .ToListAsync(ct);
        var statistics = await ctx.Set<Statistic>()
            .AsNoTracking()
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(ct);
        var totals = counters
            .Concat(statistics)
            .Where(x => IsComparableCounter(x.Key))
            .GroupBy(x => BucketStamp().Replace(x.Key, "(bucket)"), StringComparer.Ordinal);
        foreach (var total in totals)
        {
            row[$"counter {total.Key}"] = total.Sum(x => x.Value).ToString(CultureInfo.InvariantCulture);
        }

        return row;
    }

    private static async Task<Guid> RunScenarioAsync(WarpTestServer server, Scenario scenario, BarrierSignal barrier, DeleteAfterTheModeRead deleteAfterRead, CancellationToken ct)
    {
        var publisher = server.CreatePublisher();
        Guid jobId;
        switch (scenario)
        {
            case Scenario.Completed:
                jobId = await publisher.Enqueue(new UnitRequest());
                await publisher.SaveChangesAsync(ct);
                await server.WaitForJobState(jobId, State.Completed);
                break;

            case Scenario.CompletedAfterATransientWriteFailure:
            case Scenario.CompletedAfterAnOutageLongerThanThreeRetries:
                // Waits for the job to come to rest either way, so a Failed ending shows as a difference.
                jobId = await publisher.Enqueue(new UnitRequest());
                await publisher.SaveChangesAsync(ct);
                await WarpTestServer.WaitUntil(
                    "the job at rest",
                    async () =>
                    {
                        await using var read = server.CreateContext();

                        return await read.Set<Job>()
                            .AsNoTracking()
                            .Where(x => x.Id == jobId)
                            .AnyAsync(x => x.CurrentState == State.Completed || x.CurrentState == State.Failed, ct);
                    },
                    ct: ct);
                break;

            case Scenario.FailedAfterRetry:
                jobId = await publisher.Enqueue(new ThrowExceptionRequest());
                await publisher.SaveChangesAsync(ct);
                await server.WaitForJobState(jobId, State.Failed);
                break;

            case Scenario.FailedFromARowThatHadAnExpiry:
                // No enqueue path leaves an expiry on a row today; one written by hand (or by a later change) still
                // reaches a worker. Published far in the future, then made claimable with an expiry in one write.
                jobId = await publisher.Enqueue(new ThrowExceptionRequest(), new JobParameters { ScheduleTime = DateTime.UtcNow.AddHours(1) }.WithRetry(0));
                await publisher.SaveChangesAsync(ct);
                await using (var arrange = server.CreateContext())
                {
                    var now = DateTime.UtcNow;
                    await arrange.Set<Job>()
                        .Where(x => x.Id == jobId)
                        .ExecuteUpdateAsync(
                            x => x
                                .SetProperty(p => p.CurrentState, State.Enqueued)
                                .SetProperty(p => p.ScheduleTime, now)
                                .SetProperty(p => p.ExpireAt, now.AddDays(1)),
                            ct);
                }

                await server.WaitForJobState(jobId, State.Failed);
                break;

            case Scenario.Cancelled:
                jobId = await publisher.Enqueue(new CancellableRequest());
                await publisher.SaveChangesAsync(ct);
                await server.WaitForJobState(jobId, State.Processing);
                await server.CreateCommandService().DeleteJob(jobId);
                await server.WaitForJobLog(jobId, "Cancelled");
                break;

            case Scenario.CancelledAsFailed:
                // The handler reports the cancellation of its token as an error of its own (#477).
                jobId = await publisher.Enqueue(new WrapsCancellationRequest());
                await publisher.SaveChangesAsync(ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
                await server.CreateCommandService().CancelJob(jobId);
                await server.WaitForJobState(jobId, State.Failed);
                break;

            case Scenario.DeletedWhileWrappingItsCancellation:
                jobId = await publisher.Enqueue(new WrapsCancellationRequest());
                await publisher.SaveChangesAsync(ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
                await server.CreateCommandService().DeleteJob(jobId);
                await server.WaitForJobState(jobId, State.Deleted);
                break;

            case Scenario.TakenOverWhileRunning:
                // Once the monitor has written the "Processing" row, so both modes start from the same rows.
                jobId = await publisher.Enqueue(new CancelledThenPinnedRequest());
                await publisher.SaveChangesAsync(ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
                await server.WaitForJobLog(jobId, "Processing");
                await TakeOverAsync(server, jobId, ct);

                // Released again once the handler has seen its token cancelled; the host's stop then waits for its
                // worker to end the attempt.
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler was never cancelled");
                barrier.CanFinish.Release();
                break;

            case Scenario.TakenOverThenCompleted:
            case Scenario.TakenOverThenThrew:
                // A handler that ignores its token: once released after the takeover it returns, or throws an error of
                // its own. Either way the attempt ends without a write (#576).
                jobId = await publisher.Enqueue(new IgnoresTokenThenEndsRequest { Throws = scenario == Scenario.TakenOverThenThrew });
                await publisher.SaveChangesAsync(ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
                await server.WaitForJobLog(jobId, "Processing");
                await TakeOverAsync(server, jobId, ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler's token was never cancelled");
                barrier.CanFinish.Release();
                break;

            case Scenario.TakenOverThenHostStopped:
                // As above, but the handler stays held once cancelled: the host stops first (RunToRestAsync).
                jobId = await publisher.Enqueue(new CancelledThenPinnedRequest());
                await publisher.SaveChangesAsync(ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
                await server.WaitForJobLog(jobId, "Processing");
                await TakeOverAsync(server, jobId, ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler was never cancelled");
                break;

            case Scenario.CancelIgnoredThenFailedAfterReturning:
                jobId = await publisher.Enqueue(new FailsAfterReturningRequest());
                await publisher.SaveChangesAsync(ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
                await server.CreateCommandService().CancelJob(jobId);
                await server.WaitForJobState(jobId, State.Failed);
                break;

            case Scenario.ParkedByOutcome:
                jobId = await publisher.Enqueue(new ParkInFutureRequest());
                await publisher.SaveChangesAsync(ct);
                await server.WaitForJobState(jobId, State.Scheduled);
                break;

            case Scenario.CompletedWithOtelMetricsSink:
                jobId = await publisher.Enqueue(new UnitRequest());
                await publisher.SaveChangesAsync(ct);
                await server.WaitForJobState(jobId, State.Completed);
                break;

            case Scenario.DeadlineMet:
                jobId = await publisher.Enqueue(new TimeoutTotalScopeRequest());
                await publisher.SaveChangesAsync(ct);
                await server.WaitForJobState(jobId, State.Completed);
                break;

            case Scenario.DeadlineMissed:
                // One second is the shortest budget there is (it is stored in whole seconds). The handler
                // runs for thirty, so the timeout ends it at the deadline and the job is finalized as
                // Deleted at or past it: a miss.
                var budget = new JobParameters().WithTimeout(TimeSpan.FromSeconds(1), TimeoutMode.Delete, TimeoutScope.Total);
                jobId = await publisher.Enqueue(new CancellableRequest(), budget);
                await publisher.SaveChangesAsync(ct);
                await server.WaitForJobState(jobId, State.Deleted);
                break;

            case Scenario.RequeuedOnceByOutcome:
                // The requeue a Wait-mode mutex, semaphore or rate limit asks for, then a normal run.
                jobId = await publisher.Enqueue(new RequeueOnceWithReasonRequest());
                await publisher.SaveChangesAsync(ct);
                await server.WaitForJobState(jobId, State.Completed);
                break;

            case Scenario.DeletedByOutcome:
                // The deletion a Skip-mode limit or a Delete-mode timeout asks for.
                jobId = await publisher.Enqueue(new DeleteByOutcomeRequest());
                await publisher.SaveChangesAsync(ct);
                await server.WaitForJobState(jobId, State.Deleted);
                break;

            case Scenario.CancelledThenFailed:
            case Scenario.CancelledThenRequeued:
                var ending = scenario == Scenario.CancelledThenFailed ? PinnedEnding.Throw : PinnedEnding.RequeueNow;
                jobId = await publisher.Enqueue(new PinnedEndingRequest { Ending = ending }, new JobParameters().WithRetry(3, [3600]));
                await publisher.SaveChangesAsync(ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue();
                await server.CreateCommandService().DeleteJob(jobId);
                barrier.CanFinish.Release();
                await server.WaitForJobState(jobId, State.Deleted);
                break;

            case Scenario.CancelPendingThenFailed:
            case Scenario.CancelPendingThenRequeued:
                var pendingEnding = scenario == Scenario.CancelPendingThenFailed ? PinnedEnding.Throw : PinnedEnding.RequeueNow;
                jobId = await publisher.Enqueue(new PinnedEndingRequest { Ending = pendingEnding }, new JobParameters().WithRetry(3, [3600]));
                await publisher.SaveChangesAsync(ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue();
                await server.CreateCommandService().CancelJob(jobId);
                barrier.CanFinish.Release();
                await server.WaitForJobState(jobId, State.Failed);
                break;

            case Scenario.CancelReadThenDeletedThenFailed:
            case Scenario.CancelReadThenDeletedThenRequeued:
                // The cancel is on the row when the attempt writes, so the write is refused and the worker reads
                // the cancel; the delete lands after that read and before the worker writes the job again.
                var readEnding = scenario == Scenario.CancelReadThenDeletedThenFailed ? PinnedEnding.Throw : PinnedEnding.RequeueNow;
                jobId = await publisher.Enqueue(new PinnedEndingRequest { Ending = readEnding }, new JobParameters().WithRetry(3, [3600]));
                await publisher.SaveChangesAsync(ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue();
                await server.CreateCommandService().CancelJob(jobId);
                deleteAfterRead.Arm(jobId);
                barrier.CanFinish.Release();
                await server.WaitForJobState(jobId, State.Deleted);
                break;

            case Scenario.CancelPendingThenDeletedThenFailed:
            case Scenario.DeletePendingThenCancelledThenFailed:
                // Both requests are on the row before the attempt ends by itself.
                jobId = await publisher.Enqueue(new PinnedEndingRequest { Ending = PinnedEnding.Throw }, new JobParameters().WithRetry(3, [3600]));
                await publisher.SaveChangesAsync(ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue();
                var commands = server.CreateCommandService();
                if (scenario == Scenario.CancelPendingThenDeletedThenFailed)
                {
                    await commands.CancelJob(jobId);
                    await commands.DeleteJob(jobId);
                }
                else
                {
                    await commands.DeleteJob(jobId);
                    await commands.CancelJob(jobId);
                }

                barrier.CanFinish.Release();
                await server.WaitForJobState(jobId, State.Deleted);
                break;

            case Scenario.CancelledThenDeletedBeforeTheWrite:
                // The monitor has read the cancel and cancelled the handler's token; the delete comes before the
                // handler lets the cancellation out.
                jobId = await publisher.Enqueue(new CancelledThenPinnedRequest());
                await publisher.SaveChangesAsync(ct);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
                await server.CreateCommandService().CancelJob(jobId);
                (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler's token was never cancelled");
                await server.CreateCommandService().DeleteJob(jobId);
                barrier.CanFinish.Release();
                await server.WaitForJobState(jobId, State.Deleted);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown scenario");
        }

        return jobId;
    }

    // Latency histogram buckets and summed durations depend on how long this run took (a zero sum writes
    // no row at all), and the backlog gauge on when the sampler ticked: none is a property of the path.
    // The count beside each duration is compared. The errorgroup trend counter is written by the
    // error-grouping server task on its own timer, not by a worker, so whether it exists yet depends on
    // whether that task happened to tick before the host stopped.
    // What StaleJobRecovery taking the job back and another claim taking it again leave on the row: a new run id, the
    // other worker's stamp and a fresh keep-alive, still Processing.
    private static async Task TakeOverAsync(WarpTestServer server, Guid jobId, CancellationToken ct)
    {
        var runId = Guid.NewGuid();
        var workerId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var context = server.CreateContext();
        await context.Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(
                x => x
                    .SetProperty(p => p.RunId, runId)
                    .SetProperty(p => p.CurrentWorkerId, workerId)
                    .SetProperty(p => p.LastKeepAlive, now),
                ct);
    }

    private static bool IsComparableCounter(string key) =>
        !key.Contains(":pct:", StringComparison.Ordinal)
        && !key.StartsWith("errorgroup", StringComparison.Ordinal)
        && !key.Contains(":dur", StringComparison.Ordinal)
        && !key.Contains(":pcth:", StringComparison.Ordinal)
        && !key.StartsWith("qbacklog", StringComparison.Ordinal)
        && !key.StartsWith("warpsys", StringComparison.Ordinal);

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}(-\d{2}){0,2}", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BucketStamp();

    // What a value looks like once everything that legitimately differs between two runs is taken out:
    // an id is "an id", an instant is "past" or "future", and metadata is its keys with their plain values.
    private static string Shape(string property, object? value, DateTime future) => value switch
    {
        null => "null",
        Guid => "(an id)",
        DateTime instant => instant > future ? "(future)" : "(past or now)",
        string metadata when string.Equals(property, nameof(Job.Metadata), StringComparison.Ordinal) => MetadataShape(metadata),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
    };

    private static string MetadataShape(string metadata)
    {
        var pairs = MetadataSerializer.Deserialize(metadata)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => $"{x.Key}={PlainValue(x.Value)}");

        return string.Join(", ", pairs);
    }

    private static string PlainValue(object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null";
        if (Guid.TryParse(text, out _))
        {
            return "(an id)";
        }

        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _) && text.Length >= 10
            ? "(an instant)"
            : text;
    }

    // The first and the three retries every finalizing write gets, and two more.
    private const int OutageFailures = 6;

    private static object Resolve(ServiceDescriptor descriptor, IServiceProvider services) =>
        descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(services)
            ?? ActivatorUtilities.CreateInstance(services, descriptor.ImplementationType!);

    // Fails the first `failures` saves that write a job Completed (one by default), as EF reports a transient provider
    // error (a dropped connection, a command timeout). Only the single worker's finalization saves a Completed job
    // through EF; the dispatcher's completion is a raw statement this never sees (CompletionStatementFails fails that
    // one), and its retry of a single failure is CompletionBatchTests.FlushAsync_TransientDbExceptionOnTheFirstAttempt_CompletesEveryJob.
    private sealed class CompletionWriteFailsOnce(int failures = 1) : SaveChangesInterceptor
    {
        private int _failures;

        public bool Fired => Failures > 0;

        public int Failures => Volatile.Read(ref _failures);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var completing = eventData.Context?.ChangeTracker
                .Entries<Job>()
                .Any(x => x.State == EntityState.Modified && x.Entity.CurrentState == State.Completed) == true;
            if (completing)
            {
                Fail();
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        // Throws while failures are left.
        public void Fail()
        {
            if (Interlocked.Increment(ref _failures) <= failures)
            {
                throw new DbUpdateException("Injected: the completion write failed", new InjectedTransientDbException());
            }

            Interlocked.Decrement(ref _failures);
        }
    }

    // Forwards every query to the provider's, failing the dispatcher's completion statement as the outage asks. Not
    // sealed: DispatchProxy.Create derives from it.
    internal class CompletionStatementFails : DispatchProxy
    {
        private IWarpSqlQueries<TestContext> _target = null!;
        private Action _fail = null!;

        public static IWarpSqlQueries<TestContext> Wrap(IWarpSqlQueries<TestContext> target, Action fail)
        {
            var proxy = Create<IWarpSqlQueries<TestContext>, CompletionStatementFails>();
            var self = (CompletionStatementFails)(object)proxy;
            self._target = target;
            self._fail = fail;

            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (string.Equals(targetMethod.Name, nameof(IWarpSqlQueries<TestContext>.CompleteJobsAsync), StringComparison.Ordinal))
            {
                try
                {
                    _fail();
                }
                catch (DbUpdateException ex)
                {
                    return Task.FromException<IReadOnlyCollection<Guid>>(ex);
                }
            }

            try
            {
                return targetMethod.Invoke(_target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    // Deletes the armed job from another connection right after the worker has read its row's cancellation mode
    // (the read that follows a refused finalizing write, in either mode), as that read's reader closes: after the
    // worker has the cancel and before it writes the job again. Recognised by shape: a SELECT of the mode and the
    // run id that is not a whole-row load. Both modes' reads after a refusal, and nothing else the host sends while
    // the monitor is held off, fit it.
    private sealed class DeleteAfterTheModeRead(IDatabaseFixture fixture) : DbCommandInterceptor
    {
        private Guid _jobId;
        private int _state;
        private DbCommand? _read;

        public bool Fired => Volatile.Read(ref _state) == 3;

        public void Arm(Guid jobId)
        {
            _jobId = jobId;
            Volatile.Write(ref _state, 1);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Note(command, eventData.Context);

            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Note(command, eventData.Context);

            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (ReferenceEquals(command, Volatile.Read(ref _read)) && Interlocked.CompareExchange(ref _state, 3, 2) == 2)
            {
                await using var deleting = fixture.CreateContext();
                await TestTasks.CreateJobCommandService(deleting).DeleteJob(_jobId);
            }

            return result;
        }

        private void Note(DbCommand command, DbContext? context)
        {
            if (context == null || Volatile.Read(ref _state) != 1)
            {
                return;
            }

            var job = context.Model.FindEntityType(typeof(Job))!;
            var text = command.CommandText;
            if (text.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && Names(text, job, nameof(Job.RunId))
                && Names(text, job, nameof(Job.CancellationMode))
                && !Names(text, job, nameof(Job.Message))
                && Interlocked.CompareExchange(ref _read, command, null) == null)
            {
                Volatile.Write(ref _state, 2);
            }
        }

        // Whether the statement names the column, quoted or not (PostgreSQL leaves a lower-case name bare).
        private static bool Names(string text, Microsoft.EntityFrameworkCore.Metadata.IEntityType job, string property)
        {
            var column = job.FindProperty(property)!.GetColumnName();

            return Regex.IsMatch(text, $@"(?<![\w]){Regex.Escape(column)}(?![\w])", RegexOptions.None, TimeSpan.FromSeconds(1));
        }
    }
}
