using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Logging;
using Warp.Core.Notifications;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.Observability;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Worker;

// Single-worker mode, a handler that returned and a finalizing write that fails transiently (#547). The write is
// retried as the dispatcher retries its completion flush; a failure that outlasts the retries leaves the job
// Processing for StaleJobRecovery. Either way the job never ends Failed because of its own completion write. The
// case where the write fails once and then goes through is in WorkerPathLockstepTests (both modes).
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class TransientFinalizingWriteTestsBase : IntegrationTestBase
{
    protected TransientFinalizingWriteTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    // The COMMIT reached the database and its reply was lost. The retry finds the run id gone and is discarded: the
    // job is Completed once, with one terminal row, and is never requeued or failed. Its counters are not counted,
    // as in dispatcher mode, where the retried statement writes nothing.
    [TimedFact]
    public async Task GetAndProcessJob_CompletionCommittedAndItsReplyLost_IsCompletedOnce()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var replyLost = new ReplyLostAfterTheCompletionCommits();
        Guid jobId;
        await using (var server = await StartSingleWorkerAsync(replyLost))
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new UnitRequest());
            await publisher.SaveChangesAsync(ct);

            await replyLost.Fired.Task.WaitAsync(ct);
        }

        await using var ctx = Fixture.CreateContext();
        var job = await ctx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, ct);
        job.CurrentState.ShouldBe(State.Completed);
        job.RunId.ShouldBeNull();
        job.CurrentWorkerId.ShouldBeNull();

        var events = await EventsOf(ctx, jobId);
        events.Count(x => x is "Completed" or "Failed" or "Deleted").ShouldBe(1);
        events.ShouldContain("Completed");
        events.ShouldNotContain("Requeued");
        (await CountedAsync(ctx, "stats:failed")).ShouldBe(0);
    }

    // The same lost reply, seen from the meters and the log. The retry carries the attempt's diagnostic rows again (its
    // "Processing" row here), which the lost COMMIT did write: PostgreSQL reports their duplicate key before EF can see
    // that the run id is gone. That is still the refused retry, discarded: one succeeded execution, no failure arm, no
    // Error.
    [TimedFact]
    public async Task GetAndProcessJob_CompletionCommittedAndItsReplyLost_RecordsOneSucceededExecution()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var application = $"reply-lost-{Guid.NewGuid():N}";
        var replyLost = new ReplyLostAfterTheCompletionCommits();
        var executions = new List<string?>();
        using var listener = CaptureExecutions(application, executions);
        var logs = new CapturingLoggerProvider();
        Guid jobId;
        await using (var server = await StartSingleWorkerAsync(replyLost, application, logs: logs))
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new UnitRequest());
            await publisher.SaveChangesAsync(ct);

            await replyLost.Fired.Task.WaitAsync(ct);
            await WarpTestServer.WaitUntil("the run's execution is recorded", () => Task.FromResult(Recorded(executions)), ct: ct);
        }

        lock (executions)
        {
            executions.ShouldBe(["succeeded"]);
        }

        // The worker's own lines ("Worker fetch failed" is WarpWorker's): EF logs the injected failure and the refused
        // command at Error itself, and server tasks cut off by the stop log theirs.
        logs.Logs
            .Where(x => x.Level >= LogLevel.Error)
            .Where(x => x.Category.Contains(".WarpWorker", StringComparison.Ordinal))
            .Select(x => $"{x.Category}: {x.Message}")
            .ShouldBeEmpty();

        await using var ctx = Fixture.CreateContext();
        var job = await ctx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, ct);
        job.CurrentState.ShouldBe(State.Completed);
        var events = await EventsOf(ctx, jobId);
        events.Count(x => x is "Completed" or "Failed" or "Deleted").ShouldBe(1);
        events.Count(x => x is "Processing").ShouldBe(1);
        (await CountedAsync(ctx, "stats:failed")).ShouldBe(0);
    }

    // The same lost reply, and the read that confirms it (is the row still this run's?) times out once: that read is
    // part of the finalizing write and is retried with it, within the same bound. The run is not sent to the failure
    // arm: one succeeded execution, no Error.
    [TimedFact]
    public async Task GetAndProcessJob_CompletionReplyLostAndTheOwnershipReadFailsOnce_RecordsOneSucceededExecution()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var application = $"reply-lost-read-{Guid.NewGuid():N}";
        var replyLost = new ReplyLostAfterTheCompletionCommits();
        var readFails = new OwnershipReadFailsOnceAfter(replyLost);
        var executions = new List<string?>();
        using var listener = CaptureExecutions(application, executions);
        var logs = new CapturingLoggerProvider();
        Guid jobId;
        await using (var server = await StartSingleWorkerAsync(replyLost, application, logs: logs, also: readFails))
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new UnitRequest());
            await publisher.SaveChangesAsync(ct);

            await replyLost.Fired.Task.WaitAsync(ct);
            await WarpTestServer.WaitUntil("the run's execution is recorded", () => Task.FromResult(Recorded(executions)), ct: ct);
        }

        readFails.Fired.ShouldBeTrue("the ownership read was failed once");
        lock (executions)
        {
            executions.ShouldBe(["succeeded"]);
        }

        logs.Logs
            .Where(x => x.Level >= LogLevel.Error)
            .Where(x => x.Category.Contains(".WarpWorker", StringComparison.Ordinal))
            .Select(x => $"{x.Category}: {x.Message}")
            .ShouldBeEmpty();

        await using var ctx = Fixture.CreateContext();
        (await ctx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, ct)).CurrentState.ShouldBe(State.Completed);
        var events = await EventsOf(ctx, jobId);
        events.Count(x => x is "Completed" or "Failed" or "Deleted").ShouldBe(1);
        (await CountedAsync(ctx, "stats:failed")).ShouldBe(0);
    }

    // A batch's child whose completion COMMIT went through with its reply lost: the retry is refused (PostgreSQL by the
    // duplicate key, SQL Server and SQLite by the run id) and discarded, yet the job's ending is stored, so the run still
    // names the batch to the Orchestrator. Without the wake a parent waits for the sweep, and with
    // OrchestrationInterval = null for good. The dispatcher wakes for every job it flushes (rule 8.33 lockstep).
    [TimedFact]
    public async Task GetAndProcessJob_ChildCompletionReplyLost_StillSignalsItsParent()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var serverId = Guid.NewGuid();
        var workerId = Guid.NewGuid();
        await TestWorkerHarness.SeedServerAndWorkerAsync(Fixture, serverId, workerId, ct);
        var parentId = Guid.NewGuid();
        Guid childId;
        await using (var ctx = Fixture.CreateContext())
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = parentId,
                Kind = JobKind.Batch,
                CurrentState = State.Processing,
                Type = "batch",
                Message = "{}",
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
            });
            var child = new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Enqueued,
                Type = typeof(UnitRequest).AssemblyQualifiedName,
                Message = "{}",
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                ParentJobId = parentId,
            };
            ctx.Set<Job>().Add(child);
            await ctx.SaveChangesAsync(ct);
            childId = child.Id;
        }

        var signals = new ServerTaskSignals<TestContext>();
        var replyLost = new ReplyLostAfterTheCompletionCommits();
        var (worker, _) = TestWorkerHarness.Create(
            Fixture,
            new Warp.Core.Services.WarpCounterBuffer(),
            serverId,
            workerId,
            signals: signals,
            clock: new BackoffClock(DateTimeOffset.UtcNow),
            interceptor: replyLost,
            classifyErrors: true);

        (await worker.GetAndProcessJob(CancellationToken.None)).ShouldBeTrue();

        replyLost.Fired.Task.IsCompleted.ShouldBeTrue("the COMMIT went through and its reply was lost");
        await using (var read = Fixture.CreateContext())
        {
            (await read.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == childId, ct)).CurrentState.ShouldBe(State.Completed);
        }

        signals.TakeFinalizedParents(sweepEvery: null).Parents.ShouldContain(parentId);
    }

    // A rescheduled attempt whose job is marked for deletion while it runs: the delete turns its ending into Deleted
    // (rule 8.5), that COMMIT goes through and its reply is lost, and the retry, which stages the attempt's own Scheduled
    // ending again, is refused. The stored row is Deleted, so the wake names the job as settled (a continuation may wait
    // on it); the Orchestrator reads the stored state, so the hint is harmless whatever the row holds. Through a real
    // server: the harness's context carries no CancellationMode token, so it never sees the delete.
    [TimedFact]
    public async Task GetAndProcessJob_DeletedWhileItRanAndTheReplyLost_NamesTheJobAsSettled()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var replyLost = new ReplyLostAfterTheCompletionCommits(State.Deleted);
        var transport = new RecordingTransport();
        await using var server = await StartSingleWorkerAsync(replyLost, transport: transport);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new DeletedWhileItRunsRequest());
        await publisher.SaveChangesAsync(ct);

        var settledPart = ";" + jobId.ToString("N");
        await WarpTestServer.WaitUntil(
            "the finalized wake naming the job as settled",
            () => Task.FromResult(transport.Finalized.Any(x => x?.EndsWith(settledPart, StringComparison.Ordinal) == true)),
            TimeSpan.FromSeconds(5),
            ct);

        replyLost.Fired.Task.IsCompleted.ShouldBeTrue("the Deleted ending committed and its reply was lost");
        (await ReadAsync(jobId, ct)).CurrentState.ShouldBe(State.Deleted);
    }

    // The same lost reply through a real server, where SQL Server and SQLite refuse the retry by the run id (a
    // concurrency conflict) and PostgreSQL by the duplicate key: on either path the job's finalized wake is sent once
    // the retry is discarded, naming the job itself (a continuation may wait on it).
    [TimedFact]
    public async Task GetAndProcessJob_CompletionReplyLost_StillSendsTheFinalizedWake()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var replyLost = new ReplyLostAfterTheCompletionCommits();
        var wakesAfterTheLostReply = 0;
        await using var server = await StartSingleWorkerAsync(replyLost);
        using var subscription = server.Signals.Subscribe(ServerTaskSignal.JobFinalized, () =>
        {
            if (replyLost.Fired.Task.IsCompleted)
            {
                Interlocked.Increment(ref wakesAfterTheLostReply);
            }
        });

        var publisher = server.CreatePublisher();
        await publisher.Enqueue(new UnitRequest());
        await publisher.SaveChangesAsync(ct);
        await replyLost.Fired.Task.WaitAsync(ct);

        await WarpTestServer.WaitUntil(
            "the finalized wake after the refused retry",
            () => Task.FromResult(Volatile.Read(ref wakesAfterTheLostReply) > 0),
            TimeSpan.FromSeconds(3),
            ct: ct);
    }

    // The write fails every time. The worker retries past the three retries every write gets, for as long as the job's
    // lease holds (half of InvisibilityTimeout after its keep-alive), then leaves the job Processing, its row as the
    // claim left it, for StaleJobRecovery, and takes the next job: no Failed row, nothing counted.
    // On a fake clock that moves only with the backoffs: the lease is measured on the worker's clock, and on the real one
    // the window (2 s after the claim) was eaten by whatever delayed the write, on SQLite a startup server task holding
    // the one write lock, on a loaded machine the handler's first run, and the test saw the three retries only. Here the
    // tries land 0, .05, .15, .35, .75, 1.55 and 3.15 s after the claim: the seventh is past the lease.
    [TimedFact]
    public async Task GetAndProcessJob_CompletionWriteFailsUntilTheLeaseEnds_LeavesTheJobProcessingAndTakesTheNext()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var serverId = Guid.NewGuid();
        var workerId = Guid.NewGuid();
        await TestWorkerHarness.SeedServerAndWorkerAsync(Fixture, serverId, workerId, ct);
        var jobId = await InsertEnqueuedAsync(typeof(UnitRequest), ct);

        var counters = new Warp.Core.Services.WarpCounterBuffer();
        var failing = new CompletionSaveFailsTransiently { JobId = jobId };
        var (worker, _) = TestWorkerHarness.Create(
            Fixture,
            counters,
            serverId,
            workerId,
            clock: new BackoffClock(DateTimeOffset.UtcNow),
            interceptor: failing,
            configure: x => x.InvisibilityTimeout = TimeSpan.FromSeconds(4));

        (await worker.GetAndProcessJob(CancellationToken.None)).ShouldBeTrue();

        failing.Calls.ShouldBe(7, "retried past the three retries while the lease held, and no longer");
        await using (var ctx = Fixture.CreateContext())
        {
            var job = await ctx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, ct);
            job.CurrentState.ShouldBe(State.Processing);
            job.RunId.ShouldNotBeNull("the row is still the claim's, for StaleJobRecovery");
            var events = await EventsOf(ctx, jobId);
            events.ShouldNotContain("Completed");
            events.ShouldNotContain("Failed");
        }

        // The worker takes the next job.
        var nextId = await InsertEnqueuedAsync(typeof(UnitRequest), ct);
        (await worker.GetAndProcessJob(CancellationToken.None)).ShouldBeTrue();

        await using var read = Fixture.CreateContext();
        (await read.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == nextId, ct)).CurrentState.ShouldBe(State.Completed);

        // The next job's completion only, nothing for the stuck job's unwritten ending.
        var counted = counters.Drain().ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        counted.GetValueOrDefault("stats:succeeded").ShouldBe(1);
        counted.ShouldNotContainKey("stats:failed");
    }

    // The write fails once and goes through at the retry: one handler run, so one execution on the meters, not one
    // per finalizing attempt.
    [TimedFact]
    public async Task GetAndProcessJob_CompletionWriteFailsOnceThenGoesThrough_RecordsOneExecution()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var application = $"transient-write-{Guid.NewGuid():N}";
        var failing = new CompletionSaveFailsTransiently(failures: 1);
        var executions = new List<string?>();
        using var listener = CaptureExecutions(application, executions);
        Guid jobId;
        await using (var server = await StartSingleWorkerAsync(failing, application))
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new UnitRequest());
            await publisher.SaveChangesAsync(ct);

            await WarpTestServer.WaitUntil(
                "the job is Completed",
                async () =>
                {
                    await using var read = server.CreateContext();

                    return await read.Set<Job>()
                        .AsNoTracking()
                        .AnyAsync(x => x.Id == jobId && x.CurrentState == State.Completed, ct);
                },
                ct: ct);
        }

        failing.Calls.ShouldBe(1, "the first write failed and the retry went through");
        lock (executions)
        {
            executions.ShouldBe(["succeeded"]);
        }
    }

    // The host stops while the write keeps failing: retries past the three every write gets end FinalizingWriteRetry.
    // StopBudget (5 s) after the first failure the worker sees past the stop, on the monotonic clock, not at the lease (an
    // hour here) and not 5 s after the first failure. The fake clock moves with every backoff, so nothing sleeps: the
    // failures land at 0, .05, .15, .35, .75, 1.55 (the stop), 3.15, 5.15 and 7.15 s; the ninth is 5.6 s past the stop.
    [TimedFact]
    public async Task GetAndProcessJob_HostStopsWhileTheCompletionWriteKeepsFailing_StopsRetryingAfterTheStopBudget()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var serverId = Guid.NewGuid();
        var workerId = Guid.NewGuid();
        await TestWorkerHarness.SeedServerAndWorkerAsync(Fixture, serverId, workerId, ct);
        var jobId = await InsertEnqueuedAsync(typeof(UnitRequest), ct);

        using var stopping = new CancellationTokenSource();
        var failing = new CompletionSaveFailsTransiently { StopAtCall = 6, Stop = stopping };
        var (worker, _) = TestWorkerHarness.Create(
            Fixture,
            new Warp.Core.Services.WarpCounterBuffer(),
            serverId,
            workerId,
            clock: new BackoffClock(DateTimeOffset.UtcNow),
            interceptor: failing,
            configure: x => x.InvisibilityTimeout = TimeSpan.FromHours(2));

        (await worker.GetAndProcessJob(stopping.Token)).ShouldBeTrue();

        failing.Calls.ShouldBe(9, "measured from the failure at the stop: 8 from the first failure, hundreds to the lease");
        await using var ctx = Fixture.CreateContext();
        var job = await ctx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, ct);
        job.CurrentState.ShouldBe(State.Processing, "left for StaleJobRecovery");
        job.RunId.ShouldNotBeNull();
    }

    // Retried writes of endings that change the job beyond its state (#547): the first COMMIT fails without reaching the
    // database, after EF has taken the save as done. The retry must still write the attempt's schedule time, handler
    // type and policy stamp, not the row as the claim left it.
    [TimedFact]
    public async Task GetAndProcessJob_RetryRescheduledAttemptWhoseCommitFailsOnce_WritesItsScheduleAndStamp()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var fault = new CommitFailsOnceBeforeTheDatabase(State.Scheduled);
        var before = DateTime.UtcNow;
        Guid jobId;
        await using (var server = await StartSingleWorkerAsync(fault))
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new RetriedLaterRequest());
            await publisher.SaveChangesAsync(ct);
            await WaitForStateAsync(server, jobId, State.Scheduled, ct);
        }

        fault.Fired.ShouldBeTrue();
        var job = await ReadAsync(jobId, ct);
        job.ScheduleTime.ShouldBeGreaterThan(before.AddSeconds(99), "Retry's first delay, 100 s");
        job.ScheduleTime.ShouldBeLessThan(DateTime.UtcNow.AddSeconds(101));
        job.HandlerType.ShouldBeNull("a requeued job is routed again (rule 8.14)");
        var metadata = MetadataOf(job);
        metadata["RetriedTimes"].ShouldBe("1");
        metadata["MaxRetries"].ShouldBe("3");
        job.RunId.ShouldBeNull();
        job.CurrentWorkerId.ShouldBeNull();
        await using var ctx = Fixture.CreateContext();
        (await EventsOf(ctx, jobId)).Count(x => x is "Scheduled").ShouldBe(1);
    }

    [TimedFact]
    public async Task GetAndProcessJob_WaitModeRefusalWhoseCommitFailsOnce_WritesItsScheduleAndStamp()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var fault = new CommitFailsOnceBeforeTheDatabase(State.Scheduled);
        Guid refusedId;
        await using (var server = await StartSingleWorkerAsync(fault))
        {
            // One worker: the first takes the hour's only start, the second is refused and rescheduled.
            var publisher = server.CreatePublisher();
            var admittedId = await publisher.Enqueue(new HourlyWaitRequest());
            await publisher.SaveChangesAsync(ct);
            await WaitForStateAsync(server, admittedId, State.Completed, ct);
            refusedId = await publisher.Enqueue(new HourlyWaitRequest());
            await publisher.SaveChangesAsync(ct);
            await WaitForStateAsync(server, refusedId, State.Scheduled, ct);
        }

        fault.Fired.ShouldBeTrue();
        var job = await ReadAsync(refusedId, ct);
        job.ScheduleTime.ShouldBeGreaterThan(DateTime.UtcNow.AddMinutes(30), "the next start, about an hour out");
        job.HandlerType.ShouldBeNull("a requeued job is routed again (rule 8.14)");
        var metadata = MetadataOf(job);
        metadata["RateLimitKey"].ShouldBe("finalizing-retry-wait");
        metadata["RateLimitWindowSeconds"].ShouldBe("3600");
        await using var ctx = Fixture.CreateContext();
        (await EventsOf(ctx, refusedId)).Count(x => x is "Scheduled").ShouldBe(1);
    }

    [TimedFact]
    public async Task GetAndProcessJob_FailedAttemptWhoseCommitFailsOnce_WritesItsHandlerAndStamp()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var fault = new CommitFailsOnceBeforeTheDatabase(State.Failed);
        Guid jobId;
        DateTime scheduled;
        await using (var server = await StartSingleWorkerAsync(fault))
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new FailsWithoutRetryRequest());
            await publisher.SaveChangesAsync(ct);
            scheduled = (await ReadAsync(jobId, ct)).ScheduleTime;
            await WaitForStateAsync(server, jobId, State.Failed, ct);
        }

        fault.Fired.ShouldBeTrue();
        var job = await ReadAsync(jobId, ct);
        job.ScheduleTime.ShouldBe(scheduled, "a failed job keeps its schedule");
        job.HandlerType.ShouldNotBeNull("the handler that ran");
        job.ExpireAt.ShouldBeNull("a failed job never expires (rule 8.2)");
        MetadataOf(job)["MaxRetries"].ShouldBe("0");
        await using var ctx = Fixture.CreateContext();
        (await EventsOf(ctx, jobId)).Count(x => x is "Failed").ShouldBe(1);
        (await CountedAsync(ctx, "stats:failed")).ShouldBe(1);
    }

    private static Dictionary<string, string> MetadataOf(Job job) =>
        System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(job.Metadata!)!
            .ToDictionary(x => x.Key, x => x.Value.ValueKind == System.Text.Json.JsonValueKind.String ? x.Value.GetString()! : x.Value.GetRawText(), StringComparer.Ordinal);

    private static Task WaitForStateAsync(WarpTestServer server, Guid jobId, State state, CancellationToken ct) =>
        WarpTestServer.WaitUntil(
            $"the job is {state}",
            async () =>
            {
                await using var read = server.CreateContext();

                return await read.Set<Job>()
                    .AsNoTracking()
                    .AnyAsync(x => x.Id == jobId && x.CurrentState == state, ct);
            },
            ct: ct);

    private async Task<Job> ReadAsync(Guid jobId, CancellationToken ct)
    {
        await using var ctx = Fixture.CreateContext();

        return await ctx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, ct);
    }

    private async Task<Guid> InsertEnqueuedAsync(Type request, CancellationToken ct)
    {
        await using var ctx = Fixture.CreateContext();
        var job = new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Enqueued,
            Type = request.AssemblyQualifiedName,
            Message = "{}",
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
        };
        ctx.Set<Job>().Add(job);
        await ctx.SaveChangesAsync(ct);

        return job.Id;
    }

    private static MeterListener CaptureExecutions(string application, List<string?> outcomes)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                // By name: the instrument is published while WarpTelemetry's fields are being set, so a reference
                // comparison can see its field still null.
                if (string.Equals(instrument.Meter.Name, "Warp", StringComparison.Ordinal)
                    && string.Equals(instrument.Name, "warp.job.execution.total", StringComparison.Ordinal))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? outcome = null;
            var mine = false;
            foreach (var tag in tags)
            {
                mine |= string.Equals(tag.Key, WarpTelemetryAttributes.MeterApplication, StringComparison.Ordinal)
                    && string.Equals(tag.Value as string, application, StringComparison.Ordinal);
                if (string.Equals(tag.Key, WarpTelemetryAttributes.JobMeterOutcome, StringComparison.Ordinal))
                {
                    outcome = tag.Value as string;
                }
            }

            if (mine)
            {
                lock (outcomes)
                {
                    outcomes.Add(outcome);
                }
            }
        });
        listener.Start();

        return listener;
    }

    private static bool Recorded(List<string?> executions)
    {
        lock (executions)
        {
            return executions.Count > 0;
        }
    }

    private static async Task<List<string>> EventsOf(TestContext ctx, Guid jobId) =>
        await ctx.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .Select(x => x.EventType)
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);

    // Pending Counter rows and folded Statistic rows together: the host's stop wrote its buffer.
    private static async Task<long> CountedAsync(TestContext ctx, string key)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var counters = await ctx.Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key == key)
            .SumAsync(x => (long)x.Value, ct);
        var statistics = await ctx.Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key == key)
            .SumAsync(x => x.Value, ct);

        return counters + statistics;
    }

    private Task<WarpTestServer> StartSingleWorkerAsync(IInterceptor fault, string? applicationName = null, CapturingLoggerProvider? logs = null, IInterceptor? also = null, IWarpNotificationTransport? transport = null) =>
        WarpTestServer.StartAsync(
            Fixture,
            config =>
            {
                config.WorkerCount = 1;
                config.ApplicationName = applicationName;

                // The single worker finalizes through EF, where the fault goes in; the dispatcher's flush retries
                // the same failure (CompletionBatchTests.FlushAsync_TransientDbExceptionOnTheFirstAttempt_*).
                config.UseDispatcher = false;

                // No monitor tick and no recovery during the test: only the finalizing write touches the row. A long
                // InvisibilityTimeout: the lease never bounds these writes' retries.
                config.LogFlushInterval = TimeSpan.FromMinutes(1);
                config.CancellationCheckInterval = TimeSpan.FromMinutes(1);
                config.InvisibilityTimeout = TimeSpan.FromHours(1);
                config.StaleJobRecoveryInterval = null;
            },
            services =>
            {
                services.AddServerContextInterceptor(fault);
                if (also != null)
                {
                    services.AddServerContextInterceptor(also);
                }

                if (logs != null)
                {
                    services.AddSingleton<ILoggerProvider>(logs);
                }

                if (transport != null)
                {
                    services.AddSingleton(transport);
                }
            });

    // Records the payload of every JobFinalized the server publishes (no relay without database push).
    private sealed class RecordingTransport : IWarpNotificationTransport
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string?> _finalized = new();

        public IEnumerable<string?> Finalized => _finalized;

        public Task PublishAsync(NotificationKind kind, string? queue, CancellationToken ct)
        {
            if (kind == NotificationKind.JobFinalized)
            {
                _finalized.Enqueue(queue);
            }

            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<Notification> ListenAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield break;
        }
    }

    // Throws, once, after the transaction that writes the job Completed (or `state`) has committed.
    private sealed class ReplyLostAfterTheCompletionCommits(State state = State.Completed) : DbTransactionInterceptor
    {
        private int _fired;

        public TaskCompletionSource Fired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            var ending = eventData.Context?.ChangeTracker.Entries<Job>().Any(x => x.Entity.CurrentState == state) == true;
            if (ending && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                Fired.TrySetResult();

                throw new InjectedTransientDbException("Injected: the reply to the COMMIT was lost");
            }

            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    // Fails, once, the read of the job row's cancellation mode under its run id (the worker's "is the row still this
    // run's?") that follows the lost reply, as a command timeout would.
    private sealed class OwnershipReadFailsOnceAfter(ReplyLostAfterTheCompletionCommits replyLost) : DbCommandInterceptor
    {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var text = command.CommandText;
            var ownershipRead = replyLost.Fired.Task.IsCompleted
                && text.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && text.Replace("_", string.Empty, StringComparison.Ordinal).Contains("CancellationMode", StringComparison.OrdinalIgnoreCase)
                && text.Replace("_", string.Empty, StringComparison.Ordinal).Contains("RunId", StringComparison.OrdinalIgnoreCase);
            if (ownershipRead && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                throw new InjectedTransientDbException("Injected: the ownership read timed out");
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // Fails the saves that write a job Completed (every one, or the first `failures`; only JobId's once it is set), as EF
    // reports a transient provider error.
    private sealed class CompletionSaveFailsTransiently(int failures = int.MaxValue) : SaveChangesInterceptor
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Guid? JobId { get; set; }

        // Cancels Stop (the worker's stopping token) at this failure, before it is thrown.
        public int StopAtCall { get; init; }

        public CancellationTokenSource? Stop { get; init; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Completing(eventData.Context) && IsTheJob(eventData.Context) && Volatile.Read(ref _calls) < failures)
            {
                if (Interlocked.Increment(ref _calls) == StopAtCall && Stop is { } stop)
                {
                    await stop.CancelAsync();
                }

                throw new DbUpdateException("Injected: the completion write failed", new InjectedTransientDbException());
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        private static bool Completing(DbContext? context) =>
            context?.ChangeTracker
                .Entries<Job>()
                .Any(x => x.Entity.CurrentState == State.Completed) == true;

        private bool IsTheJob(DbContext? context) =>
            JobId is not { } jobId
            || context?.ChangeTracker.Entries<Job>().Any(x => x.Entity.Id == jobId) == true;
    }

    // Fails, once, the COMMIT of the finalizing transaction that writes a job in `state`, before it reaches the database:
    // EF has taken the save as done (its values are the entity's original values now), the database rolls it back.
    private sealed class CommitFailsOnceBeforeTheDatabase(State state) : DbTransactionInterceptor
    {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(System.Data.Common.DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            var finalizing = eventData.Context?.ChangeTracker
                .Entries<Job>()
                .Any(x => x.Entity.CurrentState == state && x.Entity.CurrentWorkerId == null) == true;
            if (finalizing && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                throw new InjectedTransientDbException("Injected: the COMMIT failed before it reached the database");
            }

            return base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
        }
    }
}
