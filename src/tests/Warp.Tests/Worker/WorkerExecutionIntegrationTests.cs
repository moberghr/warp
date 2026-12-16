using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;
using Warp.Worker;

namespace Warp.Tests.Worker;

// What a worker does around a handler that is still running: renewing its hold on the row, and what
// becomes of a job whose handler is told to stop and does not. Each case runs in single-worker and in
// dispatcher mode, which keep separate copies of this code.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class WorkerExecutionIntegrationTestsBase : IntegrationTestBase
{
    protected WorkerExecutionIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenLongRunningHandler_WhileItRuns_ThenKeepAliveIsRenewed(bool useDispatcher)
    {
        // StaleJobRecovery requeues a Processing row whose LastKeepAlive stops moving, so a handler
        // that outlives the stale threshold depends on the job monitor renewing it.
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher, barrier);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken))
                .ShouldBeTrue("the handler never started");

            var atStart = (await server.GetJob(jobId)).LastKeepAlive;
            atStart.ShouldNotBeNull();

            await WarpTestServer.WaitUntil(
                async () => (await server.GetJob(jobId)).LastKeepAlive > atStart,
                TimeSpan.FromSeconds(5),
                Xunit.TestContext.Current.CancellationToken);
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        await server.WaitForJobState(jobId, State.Completed, TimeSpan.FromSeconds(5));
    }

    // Rule 6.12. Nothing is written for a job before its handler starts: its "Processing" log row and,
    // in dispatcher mode, the worker's id on the row arrive with the monitor's first flush and first
    // keep-alive. A job that is still running must get both without waiting for it to finish.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenLongRunningHandler_WhileItRuns_ThenItsProcessingLogAndItsWorkerAppear(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher, barrier);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(ct);

        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");

            await server.WaitForJobLog(jobId, "Processing");
            await WarpTestServer.WaitUntil(
                "The running job's row naming one of the server's workers",
                async () =>
                {
                    await using var ctx = Fixture.CreateContext();
                    var workerId = await ctx.Set<Job>().Where(x => x.Id == jobId).Select(x => x.CurrentWorkerId).SingleAsync(ct);

                    return workerId != null && await ctx.Set<Warp.Core.Data.Entities.Worker>().AnyAsync(x => x.Id == workerId, ct);
                },
                TimeSpan.FromSeconds(5),
                ct);
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        await server.WaitForJobState(jobId, State.Completed, TimeSpan.FromSeconds(5));

        var logs = await server.GetJobLogs(jobId);
        logs.Count(x => string.Equals(x.EventType, "Processing", StringComparison.Ordinal)).ShouldBe(1, "the monitor wrote it, so the completion must not write it again");
    }

    // The monitor has taken the job's "Processing" row, so the completion does not carry it, and the job
    // finishes while the monitor's save is still on its way. The host must not report itself stopped before
    // that save ends: the process exits next, and the row would be lost (seen on CI, where it landed after
    // the stop because the test process lives on).
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheMonitorIsWritingAFinishedJobsProcessingLog_WhenTheServerStops_ThenTheStopWaitsForIt(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        var hold = new HoldMonitorLogSaveInterceptor();
        var server = await StartAsync(useDispatcher, barrier, services => services.AddServerContextInterceptor(hold));
        Guid jobId;
        Task? stop = null;
        try
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new BarrierRequest());
            await publisher.SaveChangesAsync(ct);
            await hold.Held.WaitAsync(TimeSpan.FromSeconds(5), ct);
            barrier.CanFinish.Release();
            await server.WaitForJobState(jobId, State.Completed, TimeSpan.FromSeconds(3));

            // Act
            var stopping = server.GetService<IHostApplicationLifetime>().ApplicationStopping;
            var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = stopping.Register(() => stopStarted.TrySetResult());
            stop = StopServerAsync();
            await stopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Assert: everything else of an idle host stops in a few milliseconds.
            await Should.ThrowAsync<TimeoutException>(() => stop.WaitAsync(TimeSpan.FromMilliseconds(500), ct));
        }
        finally
        {
            barrier.CanFinish.Release();
            hold.Release();
            await (stop ?? StopServerAsync());
        }

        await using var context = Fixture.CreateContext();
        (await context.Set<JobLog>()
            .Where(x => x.JobId == jobId)
            .CountAsync(x => x.EventType == "Processing", ct)).ShouldBe(1);

        async Task StopServerAsync() => await server.DisposeAsync();
    }

    // How long a finished job can be without its "Processing" row when nothing fails: until the monitor's save in
    // flight ends. That very save writes it, not a later tick or the host's stop.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheMonitorIsWritingAFinishedJobsProcessingLog_WhenThatSaveEnds_ThenTheRowIsThere(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        var hold = new HoldMonitorLogSaveInterceptor();
        await using var server = await StartAsync(useDispatcher, barrier, services => services.AddServerContextInterceptor(hold));
        try
        {
            var publisher = server.CreatePublisher();
            var jobId = await publisher.Enqueue(new BarrierRequest());
            await publisher.SaveChangesAsync(ct);
            await hold.Held.WaitAsync(TimeSpan.FromSeconds(5), ct);
            barrier.CanFinish.Release();
            await server.WaitForJobState(jobId, State.Completed, TimeSpan.FromSeconds(3));
            (await server.GetJobLogs(jobId)).ShouldNotContain(x => string.Equals(x.EventType, "Processing", StringComparison.Ordinal));

            // Act
            hold.Release();
            await hold.Saved.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Assert
            (await server.GetJobLogs(jobId)).Count(x => string.Equals(x.EventType, "Processing", StringComparison.Ordinal)).ShouldBe(1);
            hold.Saves.ShouldBe(1, "the save in flight writes the row; nothing tries it again");
        }
        finally
        {
            barrier.CanFinish.Release();
            hold.Release();
        }
    }

    // The monitor's save commits and still throws, as when the connection drops before the acknowledgement
    // arrives. The rows are in the database, so a finalizing write that carried them again failed on their key:
    // the job was left Processing, to be recovered and run a second time.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheMonitorsLogSaveCommitsAndThenThrows_WhenTheHandlerSucceeds_ThenTheJobCompletesWithOneProcessingLog(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var capture = new CapturingLoggerProvider();
        Guid jobId;
        await using (var server = await StartAsync(
            useDispatcher,
            barrier,
            services =>
            {
                services.AddServerContextInterceptor(new ThrowAfterMonitorLogSaveInterceptor());
                services.AddSingleton<ILoggerProvider>(capture);
            }))
        {
            try
            {
                var publisher = server.CreatePublisher();
                jobId = await publisher.Enqueue(new BarrierRequest());
                await publisher.SaveChangesAsync(ct);

                // Logged once the monitor has decided where the rows go, so the handler cannot finish before that.
                await WarpTestServer.WaitUntil(
                    "The monitor's failed save",
                    () => Task.FromResult(capture.Messages.Any(x => x.StartsWith("Failed to write the logs of", StringComparison.Ordinal))),
                    TimeSpan.FromSeconds(5),
                    ct);
            }
            finally
            {
                barrier.CanFinish.Release();
            }

            await server.WaitForJobState(jobId, State.Completed, TimeSpan.FromSeconds(3));
        }

        await using var context = Fixture.CreateContext();
        var events = await context.Set<JobLog>()
            .Where(x => x.JobId == jobId)
            .Select(x => x.EventType)
            .ToListAsync(ct);
        events.Count(x => string.Equals(x, "Processing", StringComparison.Ordinal)).ShouldBe(1);
        events.Count(x => string.Equals(x, "Completed", StringComparison.Ordinal)).ShouldBe(1);
        events.ShouldNotContain("Failed");
        barrier.Running.CurrentCount.ShouldBe(1, "the handler ran more than once");
    }

    // The other half: a job that finishes before the monitor's first flush still gets its "Processing"
    // row, with the completion, stamped with the instant the worker took it.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenShortHandler_WhenItCompletes_ThenItsProcessingLogIsWrittenWithTheCompletion(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;

        // "Short" means the job finishes before the monitor's first tick, and the test server's tick is 100 ms:
        // on a loaded runner the job outlived it (135 ms on CI), the monitor took the row and committed it
        // just after the completion, and the test read the logs in between. A tick nothing here can outlive
        // keeps the row on the completion, which is what this test is about.
        await using var server = await StartAsync(
            useDispatcher,
            new BarrierSignal(),
            configure: cfg =>
            {
                cfg.LogFlushInterval = TimeSpan.FromMinutes(1);
                cfg.CancellationCheckInterval = TimeSpan.FromMinutes(1);
            });
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new UnitRequest());
        await publisher.SaveChangesAsync(ct);

        await server.WaitForJobState(jobId, State.Completed, TimeSpan.FromSeconds(5));

        var logs = await server.GetJobLogs(jobId);
        var processing = logs.Single(x => string.Equals(x.EventType, "Processing", StringComparison.Ordinal));
        var completed = logs.Single(x => string.Equals(x.EventType, "Completed", StringComparison.Ordinal));
        processing.WorkerId.ShouldNotBeNull();
        processing.Timestamp.ShouldBeLessThanOrEqualTo(completed.Timestamp);
    }

    // Rule 2.20: every heartbeat measures the database clock's offset again, each time off by up to half its
    // round trip. A measurement that came out smaller while a job ran stepped the clock back, and the job's
    // "Processing" row (stamped at the claim) landed after its "Completed" row (CI SQL Server, 6.5 ms).
    // The periodic heartbeat is off, so the only measurement is the one this test makes, mid-handler.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheClockIsMeasuredSmallerWhileAJobRuns_WhenItCompletes_ThenItsProcessingLogStillPrecedesItsCompletion(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher, barrier, configure: cfg => cfg.HealthCheckInterval = null);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(ct);

        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");

            // Half a second smaller: within what a measurement's error can explain (DatabaseClock.MaxSampleRoundTrip).
            var clock = server.DatabaseClock;
            var measuredAt = clock.Local.GetUtcNow();
            clock.Record(measuredAt, measuredAt, (measuredAt + clock.Offset - TimeSpan.FromMilliseconds(500)).UtcDateTime);
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        await server.WaitForJobState(jobId, State.Completed, TimeSpan.FromSeconds(5));

        // The handler can outlive a monitor tick, and then the monitor's own save writes the row, possibly just
        // after the completion (rule 6.14).
        await server.WaitForJobLog(jobId, "Processing");

        var logs = await server.GetJobLogs(jobId);
        var processing = logs.Single(x => string.Equals(x.EventType, "Processing", StringComparison.Ordinal));
        var completed = logs.Single(x => string.Equals(x.EventType, "Completed", StringComparison.Ordinal));
        processing.Timestamp.ShouldBeLessThanOrEqualTo(completed.Timestamp);
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenHandlerThatIgnoresCancellation_WhenItFinishesItsWork_ThenJobIsCompleted(bool useDispatcher)
    {
        // Rule 8.5: the work happened, so the job is Completed, and the cancellation request does not
        // outlive it on the row.
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher, barrier);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new IgnoresCancellationRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken))
                .ShouldBeTrue("the handler never started");

            await server.CreateCommandService().DeleteJob(jobId);
            (await server.GetJob(jobId)).CancellationMode.ShouldBe(CancellationMode.Graceful);
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        await server.WaitForJobLog(jobId, "Completed", timeout: TimeSpan.FromSeconds(5));

        var job = await server.GetJob(jobId);
        job.CurrentState.ShouldBe(State.Completed);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        job.CurrentWorkerId.ShouldBeNull();

        var logs = await server.GetJobLogs(jobId);
        logs.ShouldNotContain(x => string.Equals(x.EventType, "Cancelled", StringComparison.Ordinal));
    }

    // Rule 6.14: a worker group renews all its running jobs in one statement. Two jobs renewed by one
    // statement carry the same instant, which separate per-job renewals would not.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTwoLongRunningHandlersInOneGroup_WhileTheyRun_ThenOneRenewalStampsBoth(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher, barrier);
        var publisher = server.CreatePublisher();
        var first = await publisher.Enqueue(new BarrierRequest());
        var second = await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(ct);

        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the first handler never started");
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the second handler never started");

            var firstAtStart = (await server.GetJob(first)).LastKeepAlive;
            var secondAtStart = (await server.GetJob(second)).LastKeepAlive;

            // Once both have been renewed since they started, the latest renewal covered both.
            await WarpTestServer.WaitUntil(
                "Both running jobs renewed by the same statement",
                async () =>
                {
                    var a = (await server.GetJob(first)).LastKeepAlive;
                    var b = (await server.GetJob(second)).LastKeepAlive;

                    return a > firstAtStart && b > secondAtStart && a == b;
                },
                TimeSpan.FromSeconds(5),
                ct);
        }
        finally
        {
            barrier.CanFinish.Release(2);
        }

        await server.WaitForJobState(first, State.Completed, TimeSpan.FromSeconds(5));
        await server.WaitForJobState(second, State.Completed, TimeSpan.FromSeconds(5));
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenOneKeepAliveRenewalFails_WhileTheHandlerRuns_ThenLaterRenewalsStillHappen(bool useDispatcher)
    {
        // The group's job monitor shares nothing with the handler but the row. One failed renewal (a dropped
        // connection) must be logged and survived: a monitor that died there would leave a healthy,
        // still-running job to be requeued by StaleJobRecovery and run twice.
        var barrier = new BarrierSignal();
        var fault = new FailFirstKeepAliveInterceptor();
        await using var server = await StartAsync(useDispatcher, barrier, services => services.AddServerContextInterceptor(fault));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken))
                .ShouldBeTrue("the handler never started");

            var atStart = (await server.GetJob(jobId)).LastKeepAlive;
            atStart.ShouldNotBeNull();

            // The first renewal is the one that fails, so an advance here is a later one.
            await WarpTestServer.WaitUntil(
                async () => (await server.GetJob(jobId)).LastKeepAlive > atStart,
                TimeSpan.FromSeconds(6),
                Xunit.TestContext.Current.CancellationToken);

            fault.Failures.ShouldBe(1, "the renewal failure this test depends on was never injected");
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        await server.WaitForJobState(jobId, State.Completed, TimeSpan.FromSeconds(3));
    }

    [TimedFact]
    public async Task GivenSingleWorker_WhenServerStopsWhileHandlerIsRunning_ThenJobStaysProcessingForRecovery()
    {
        // The handler does not react to shutdown and the host gives up waiting after half a second.
        // The row must be left exactly as a crashed worker would leave it, Processing and still owned,
        // because that is the state StaleJobRecovery knows how to requeue. (The dispatcher-mode twin is
        // BatchedCompletionIntegrationTests.GivenShutdown_WhenServerStops_ThenPendingCompletionsAreFlushed.)
        var barrier = new BarrierSignal();
        var server = await WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = false;
                cfg.WorkerCount = 1;
            },
            services =>
            {
                services.AddSingleton(barrier);
                services.Configure<HostOptions>(x => x.ShutdownTimeout = TimeSpan.FromMilliseconds(500));
            });

        Guid jobId;
        try
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new IgnoresCancellationRequest());
            await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken))
                .ShouldBeTrue("the handler never started");
        }
        finally
        {
            await server.DisposeAsync();
        }

        try
        {
            await using var ctx = Fixture.CreateContext();
            var job = await ctx.Set<Job>()
                .AsNoTracking()
                .Where(x => x.Id == jobId)
                .SingleAsync(Xunit.TestContext.Current.CancellationToken);
            job.CurrentState.ShouldBe(State.Processing);
            job.CurrentWorkerId.ShouldNotBeNull();

            var terminal = await ctx.Set<JobLog>()
                .AsNoTracking()
                .Where(x => x.JobId == jobId)
                .Where(x => x.EventType == "Completed" || x.EventType == "Failed" || x.EventType == "Cancelled")
                .CountAsync(Xunit.TestContext.Current.CancellationToken);
            terminal.ShouldBe(0);
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        // When the handler returns, its worker still finalizes the job (the row goes to Completed, the
        // host is gone). Wait for that, so it cannot write while the next test resets the database.
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5)))
            .ShouldBeTrue("the orphaned worker did not finish");
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAHandlerThatStagesAJobWithoutSaving_WhenItCompletes_ThenTheStagedJobIsNotCommitted(bool useDispatcher)
    {
        // The handler owns its DbContext (rule 6.17): the worker neither resolves nor saves it, so a job
        // the handler staged and never saved is discarded with the handler's scope, and the handler's
        // own job still completes.
        await using var server = await StartAsync(useDispatcher, new BarrierSignal());
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new StageChildWithoutSavingRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        await server.WaitForJobState(jobId, State.Completed);

        // Assert
        var staged = await Fixture.CreateContext().Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id != jobId)
            .CountAsync(Xunit.TestContext.Current.CancellationToken);
        staged.ShouldBe(0);
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAHandlerThatStagesAJobAndThrows_WhenItFails_ThenNoUnsavedJobsWarningIsLogged(bool useDispatcher)
    {
        // The unsaved-staged-jobs warning is for work lost by a missing save. A failed attempt's staged
        // jobs are meant to be discarded, so the warning must stay quiet for it.
        var capture = new CapturingLoggerProvider();
        await using var server = await StartAsync(useDispatcher, new BarrierSignal(), services =>
        {
            services.AddSingleton<ILoggerProvider>(capture);
            services.Configure<LoggerFilterOptions>(x => x.AddFilter<CapturingLoggerProvider>("Warp", LogLevel.Information));
        });
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new StageChildThenThrowRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        await server.WaitForJobState(jobId, State.Failed);

        // Assert
        capture.Messages.ShouldNotContain(x => x.Contains("without SaveChangesAsync", StringComparison.Ordinal));
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAHandlerThatStagesAJobWithoutSaving_WhenItCompletes_ThenTheUnsavedJobsWarningIsLogged(bool useDispatcher)
    {
        // The worker does not save for the handler (rule 6.17), so this warning is the only sign that a
        // staged job was lost. It is raised when the handler's scope disposes the publisher.
        var capture = new CapturingLoggerProvider();
        await using var server = await StartAsync(useDispatcher, new BarrierSignal(), services =>
        {
            services.AddSingleton<ILoggerProvider>(capture);
            services.Configure<LoggerFilterOptions>(x => x.AddFilter<CapturingLoggerProvider>("Warp", LogLevel.Information));
        });
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new StageChildWithoutSavingRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        await server.WaitForJobState(jobId, State.Completed);

        // Assert
        capture.Messages.ShouldContain(x => x.Contains("without SaveChangesAsync", StringComparison.Ordinal));
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenInformationLoggingForTheWorker_WhenAJobRuns_ThenItsExecutingAndCompletedLinesAreLogged(bool useDispatcher)
    {
        // The per-job lines are guarded by IsEnabled (they boxed their arguments on every job even with
        // Information off); with it on they must still be written.
        var capture = new CapturingLoggerProvider();
        await using var server = await StartAsync(useDispatcher, new BarrierSignal(), services =>
        {
            services.AddSingleton<ILoggerProvider>(capture);
            services.Configure<LoggerFilterOptions>(x => x.AddFilter<CapturingLoggerProvider>("Warp.Worker", LogLevel.Information));
        });
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new UnitRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        await server.WaitForJobState(jobId, State.Completed);

        // Assert
        capture.Messages.ShouldContain(x => x.Contains("executing job " + jobId, StringComparison.Ordinal));
        capture.Messages.ShouldContain(x => x.Contains("completed job " + jobId, StringComparison.Ordinal));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue(formatter(state, exception));
            }
        }
    }

    // #347: StaleJobRecovery can take a job back while its handler still runs (a long pause, lost keep-alives)
    // and a claim can take it again, on another server or on the same worker. Only the run id tells the two
    // runs apart: here the worker id and keep-alive are left exactly as the old run knows them, which is what a
    // re-claim by the same worker that has since renewed looks like. Single-worker mode had no guard at all.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheJobIsClaimedAgainWhileItsHandlerRuns_WhenTheOldRunFinishes_ThenItLeavesTheNewRunsRow(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = useDispatcher;
                cfg.WorkerCount = 1;
                cfg.PrefetchCount = 0;
                cfg.CompletionBatchSize = 10;
                cfg.CompletionFlushInterval = TimeSpan.FromMilliseconds(50);
            },
            services => services.AddSingleton(barrier));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(ct);

        var newRun = Guid.NewGuid();
        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
            (await server.GetJob(jobId)).RunId.ShouldNotBeNull("the claim stamped no run id");

            // The new claim: same row, same worker stamps, another run.
            await using var context = Fixture.CreateContext();
            await context.Set<Job>()
                .Where(x => x.Id == jobId)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.RunId, newRun), ct);
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        // One worker: the next job runs only once the old run's finalizing write has been made (single-worker
        // mode) or handed to the group's flusher, which writes buffers in order (dispatcher mode).
        var next = await publisher.Enqueue(new UnitRequest());
        await publisher.SaveChangesAsync(ct);
        await server.WaitForJobState(next, State.Completed, TimeSpan.FromSeconds(5));

        var row = await server.GetJob(jobId);
        row.CurrentState.ShouldBe(State.Processing);
        row.RunId.ShouldBe(newRun);
    }

    private Task<WarpTestServer> StartAsync(
        bool useDispatcher,
        BarrierSignal barrier,
        Action<IServiceCollection>? configureServices = null,
        Action<WarpServerBuilder<TestContext>>? configure = null) =>
        WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = useDispatcher;
                cfg.WorkerCount = 2;
                cfg.CompletionBatchSize = 10;
                cfg.CompletionFlushInterval = TimeSpan.FromMilliseconds(50);
                configure?.Invoke(cfg);
            },
            services =>
            {
                services.AddSingleton(barrier);
                configureServices?.Invoke(services);
            });

    // Holds the monitor's save of a "Processing" row (rule 6.14). Single-worker finalization saves one through EF
    // too, but always with the job itself; the dispatcher's completion is a raw statement.
    private sealed class HoldMonitorLogSaveInterceptor : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _saves;

        public Task Held => _held.Task;

        public Task Saved => _saved.Task;

        public int Saves => Volatile.Read(ref _saves);

        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (WritesProcessingLogAlone(eventData))
            {
                Interlocked.Increment(ref _saves);
                _held.TrySetResult();
                await _release.Task;
            }

            return result;
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (WritesProcessingLogAlone(eventData))
            {
                _saved.TrySetResult();
            }

            return ValueTask.FromResult(result);
        }

        private static bool WritesProcessingLogAlone(DbContextEventData eventData)
        {
            var tracker = eventData.Context!.ChangeTracker;
            var writesProcessing = tracker
                .Entries<JobLog>()
                .Any(x => string.Equals(x.Entity.EventType, "Processing", StringComparison.Ordinal));

            return writesProcessing && !tracker.Entries<Job>().Any();
        }
    }

    // Throws once, after the monitor's save of a "Processing" row has committed (told apart from single-worker
    // finalization as above).
    private sealed class ThrowAfterMonitorLogSaveInterceptor : SaveChangesInterceptor
    {
        private int _thrown;

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            var wroteProcessing = tracker
                .Entries<JobLog>()
                .Any(x => string.Equals(x.Entity.EventType, "Processing", StringComparison.Ordinal));
            if (wroteProcessing && !tracker.Entries<Job>().Any() && Interlocked.Exchange(ref _thrown, 1) == 0)
            {
                throw new TimeoutException("Injected failure: the save committed, its acknowledgement was lost");
            }

            return ValueTask.FromResult(result);
        }
    }

    // Throws once, on the statement the worker group's monitor uses to renew its running jobs' keep-alive
    // (rule 6.14). The provider SQL names its rows "beat", which nothing else does.
    private sealed class FailFirstKeepAliveInterceptor : DbCommandInterceptor
    {
        private int _failures;

        public int Failures => Volatile.Read(ref _failures);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var renewsKeepAlive = command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains(" beat", StringComparison.OrdinalIgnoreCase);

            if (renewsKeepAlive && Interlocked.CompareExchange(ref _failures, 1, 0) == 0)
            {
                throw new InvalidOperationException("Injected failure: the keep-alive renewal could not reach the database");
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
