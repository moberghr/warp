using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Core;
using Warp.Core.CircuitBreaker;
using Warp.Core.Concurrency;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Helper;
using Warp.Core.Logging;
using Warp.Core.NoRestart;
using Warp.Core.Notifications;
using Warp.Core.RateLimit;
using Warp.Core.Retry;
using Warp.Tests.Fixtures;
using Warp.Tests.Observability;
using Warp.Tests.TestData.Handlers;
using Warp.Worker;

namespace Warp.Tests.Worker;

// A handler that ignores cancellation outlives the host that gave up on it and finishes once the host's
// service provider is gone (#446). The work happened, so its completion is written and announced.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class CompletionAfterHostStopTestsBase : IntegrationTestBase
{
    protected CompletionAfterHostStopTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    public enum LateCircuit
    {
        NoRow = 1,
        Failing = 2,
        Probe = 3,
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenPushEnabled_WhenTheHandlerFinishesAfterTheHostIsGone_ThenTheCompletionIsWrittenAndAnnounced(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var transport = new RecordingTransport();
        var logs = new CapturingLoggerProvider();
        var server = await StartAsync(useDispatcher, workers: 1, prefetch: 0, barrier, transport, logs);

        Guid jobId;
        try
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new IgnoresCancellationRequest());
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Act
        var loggedBefore = logs.Logs.Count;
        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");

        // Assert
        WorkerWarnings(logs, loggedBefore).ShouldBeEmpty();
        (await StateOfAsync(jobId)).ShouldBe(State.Completed);
        transport.Finalized.ShouldContain(x => x != null && x.Contains(jobId.ToString("N"), StringComparison.OrdinalIgnoreCase));
        (await CountedAsync("stats:succeeded")).ShouldBe(1);
    }

    [TimedFact]
    public async Task GivenTwoHandlersInOneGroup_WhenBothFinishAfterTheHostIsGone_ThenBothCompletionsAreWritten()
    {
        // Dispatcher mode only: the two share the group's one completion writer.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var logs = new CapturingLoggerProvider();
        var server = await StartAsync(useDispatcher: true, workers: 2, prefetch: 0, barrier, new RecordingTransport(), logs);

        Guid first;
        Guid second;
        try
        {
            var publisher = server.CreatePublisher();
            first = await publisher.Enqueue(new IgnoresCancellationRequest());
            second = await publisher.Enqueue(new IgnoresCancellationRequest());
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("no handler started");
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the second handler never started");
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Act
        var loggedBefore = logs.Logs.Count;
        barrier.CanFinish.Release(2);
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned workers did not finish");

        // Assert
        WorkerWarnings(logs, loggedBefore).ShouldBeEmpty();
        (await StateOfAsync(first)).ShouldBe(State.Completed);
        (await StateOfAsync(second)).ShouldBe(State.Completed);
        (await CountedAsync("stats:succeeded")).ShouldBe(2);
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTwoHandlers_WhenOnlyOneFinishesAfterTheHostIsGone_ThenItsCountersAreWritten(bool useDispatcher)
    {
        // A handler that never returns must not hold back what the other one counted.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var server = await StartAsync(useDispatcher, workers: 2, prefetch: 0, barrier, new RecordingTransport(), new CapturingLoggerProvider());
        try
        {
            var publisher = server.CreatePublisher();
            await publisher.Enqueue(new IgnoresCancellationRequest());
            await publisher.Enqueue(new IgnoresCancellationRequest());
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("no handler started");
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the second handler never started");
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Act
        barrier.CanFinish.Release();

        // Assert
        await WarpTestServer.WaitUntil(async () => await CountedAsync("stats:succeeded") == 1, TimeSpan.FromSeconds(4), ct);

        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned workers did not finish");
        (await CountedAsync("stats:succeeded")).ShouldBe(2);
    }

    [TimedFact]
    public async Task GivenAJobPrefetchedBehindTheHandler_WhenTheHandlerFinishesAfterTheHostIsGone_ThenThatJobGoesBackToTheQueue()
    {
        // Dispatcher mode only: the worker goes on to the job waiting in its channel, whose handler cannot be
        // built any more. It never ran, so it must not be written as Failed: it is handed back.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var logs = new CapturingLoggerProvider();
        var server = await StartAsync(useDispatcher: true, workers: 1, prefetch: 1, barrier, new RecordingTransport(), logs);

        Guid running;
        Guid prefetched;
        try
        {
            var publisher = server.CreatePublisher();
            running = await publisher.Enqueue(new IgnoresCancellationRequest());
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");

            prefetched = await publisher.Enqueue(new UnitRequest());
            await publisher.SaveChangesAsync(ct);
            await server.WaitForJobState(prefetched, State.Processing, TimeSpan.FromSeconds(5));
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Act
        var loggedBefore = logs.Logs.Count;
        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");

        // Assert
        (await StateOfAsync(running)).ShouldBe(State.Completed);
        (await StateOfAsync(prefetched)).ShouldBe(State.Enqueued);
        WorkerWarnings(logs, loggedBefore).ShouldBeEmpty();
    }

    // #490: a request only marks the row, so the late write is refused and the mode has to be read back, which
    // the late batch can do only through the context it holds. The check interval is far beyond the test: the
    // monitor must not be what ends the handler.
    [TimedTheory]
    [InlineData(CancellationMode.Graceful, PinnedEnding.Throw, true)]
    [InlineData(CancellationMode.Graceful, PinnedEnding.Throw, false)]
    [InlineData(CancellationMode.Graceful, PinnedEnding.RequeueNow, true)]
    [InlineData(CancellationMode.Graceful, PinnedEnding.RequeueNow, false)]
    [InlineData(CancellationMode.GracefulFail, PinnedEnding.Throw, true)]
    [InlineData(CancellationMode.GracefulFail, PinnedEnding.Throw, false)]
    [InlineData(CancellationMode.GracefulFail, PinnedEnding.RequeueNow, true)]
    [InlineData(CancellationMode.GracefulFail, PinnedEnding.RequeueNow, false)]
    public async Task GivenADeleteOrCancelPending_WhenTheAttemptEndsAfterTheHostIsGone_ThenTheJobEndsAsAsked(CancellationMode requested, PinnedEnding ending, bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var logs = new CapturingLoggerProvider();
        var server = await StartAsync(useDispatcher, workers: 1, prefetch: 0, barrier, new RecordingTransport(), logs, checkInterval: TimeSpan.FromMinutes(10));

        Guid jobId;
        try
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new PinnedEndingRequest { Ending = ending }, new JobParameters().WithRetry(3, [3600]));
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");

            var commands = server.CreateCommandService();
            await (requested == CancellationMode.GracefulFail ? commands.CancelJob(jobId) : commands.DeleteJob(jobId));
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Act
        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");

        // Assert
        await using var context = Fixture.CreateContext();
        var job = await context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .SingleAsync(ct);
        var cancelled = requested == CancellationMode.GracefulFail;
        job.CurrentState.ShouldBe(cancelled ? State.Failed : State.Deleted);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        job.RunId.ShouldBeNull();

        var rows = await context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .ToListAsync(ct);
        var exceptions = rows
            .Where(x => x.Exception != null)
            .Select(x => x.Exception!)
            .ToList();
        if (ending == PinnedEnding.Throw)
        {
            // The handler's own: the circuit breaker counts the failure after it, late too, without taking its place.
            exceptions.ShouldHaveSingleItem().ShouldContain("Failed by itself");
        }
        else
        {
            exceptions.ShouldBeEmpty();
        }

        (await CountedAsync(cancelled ? "stats:failed-cancelled" : "stats:deleted")).ShouldBe(1);
    }

    // The handler was entered and then threw ObjectDisposedException at the stopped host: it ran, so this is an ordinary
    // failure (retried or failed), never a job left Processing for recovery to run a second time.
    [TimedTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task GivenAnEnteredHandler_WhenItThrowsObjectDisposedAfterTheHostIsGone_ThenItFailsOrRetriesNormally(bool withRetry, bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var logs = new CapturingLoggerProvider();
        var server = await StartAsync(useDispatcher, workers: 1, prefetch: 0, barrier, new RecordingTransport(), logs);

        Guid jobId;
        try
        {
            var publisher = server.CreatePublisher();
            var parameters = withRetry ? new JobParameters().WithRetry(3, [3600]) : new JobParameters().WithRetry(0);
            jobId = await publisher.Enqueue(new PinnedEndingRequest { Ending = PinnedEnding.ThrowDisposed }, parameters);
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Act
        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");

        // Assert
        (await StateOfAsync(jobId)).ShouldBe(withRetry ? State.Scheduled : State.Failed);
        await using var context = Fixture.CreateContext();
        var exceptions = await context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .Where(x => x.Exception != null)
            .Select(x => x.Exception!)
            .ToListAsync(ct);
        exceptions.ShouldHaveSingleItem().ShouldContain("Failed by the stopped host");
    }

    // The host disposes its services while a behaviour before the handler still needs them (a policy store's read):
    // the handler never ran, so the job goes back to the queue at once, counted nowhere and announced. Not left
    // Processing, where recovery would fail it for its NoRestart policy although nothing ran. The retry the outer
    // Retry behaviour planned in answer to the exception is not spent. A new host then runs it.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenABehaviourBeforeTheHandler_WhenTheHostIsGoneBeforeTheHandlerIsEntered_ThenTheNoRestartJobGoesBackToTheQueueAndLaterCompletes(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var transport = new RecordingTransport();
        var logs = new CapturingLoggerProvider();
        var server = await StartAsync(useDispatcher, workers: 1, prefetch: 0, barrier, transport, logs);

        Guid jobId;
        try
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new ScopeBeforeHandlerRequest(), new JobParameters().WithRestart(false).WithRetry(3, [3600]));
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the behaviour never started");
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Act
        var loggedBefore = logs.Logs.Count;
        var announcedBefore = transport.Enqueued.Count;
        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");

        // Assert
        await using (var context = Fixture.CreateContext())
        {
            var job = await context.Set<Job>()
                .AsNoTracking()
                .Where(x => x.Id == jobId)
                .SingleAsync(ct);
            job.CurrentState.ShouldBe(State.Enqueued);
            job.RunId.ShouldBeNull();
            job.CurrentWorkerId.ShouldBeNull();
            job.LastKeepAlive.ShouldBeNull();
            job.HandlerType.ShouldBeNull();
            job.Metadata.ShouldNotBeNull().ShouldNotContain(WarpTelemetryAttributes.RetryMetadataRetriedTimesKey);
            (await context.Set<JobLog>().Where(x => x.JobId == jobId).Where(x => x.Exception != null).CountAsync(ct)).ShouldBe(0);
            (await context.Set<JobLog>().Where(x => x.JobId == jobId).Where(x => x.Message == NeverStartedHandBack.Message).CountAsync(ct)).ShouldBe(1);
            (await context.Set<ErrorOccurrence>().CountAsync(ct)).ShouldBe(0);
        }

        (await CountedWithPrefixAsync("stats:")).ShouldBe(0);
        transport.Enqueued.Skip(announcedBefore).ShouldContain("default");
        WorkerWarnings(logs, loggedBefore).ShouldBeEmpty();

        // A new host runs it. Stopped before counting: the worker's counters are written in the background.
        var next = await StartAsync(useDispatcher, workers: 1, prefetch: 0, barrier, new RecordingTransport(), new CapturingLoggerProvider());
        try
        {
            await next.WaitForJobState(jobId, State.Completed, TimeSpan.FromSeconds(5));
        }
        finally
        {
            await next.DisposeAsync();
        }

        (await CountedAsync("stats:succeeded")).ShouldBe(1);
        (await CountedAsync("stats:failed")).ShouldBe(0);
        (await CountedAsync("stats:requeued")).ShouldBe(0);
    }

    // The same job with a cancel or a delete requested while it was held before its handler: the request wins over the
    // hand-back (rule 8.5), and the job is neither put back nor announced. The check interval is far beyond the test,
    // so the monitor does not cancel the attempt: only the hand-back's own write meets the request.
    [TimedTheory]
    [InlineData(CancellationMode.Graceful, true)]
    [InlineData(CancellationMode.Graceful, false)]
    [InlineData(CancellationMode.GracefulFail, true)]
    [InlineData(CancellationMode.GracefulFail, false)]
    public async Task GivenADeleteOrCancelPending_WhenTheHostIsGoneBeforeTheHandlerIsEntered_ThenTheRequestWinsOverTheHandBack(CancellationMode requested, bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var transport = new RecordingTransport();
        var logs = new CapturingLoggerProvider();
        var server = await StartAsync(useDispatcher, workers: 1, prefetch: 0, barrier, transport, logs, checkInterval: TimeSpan.FromMinutes(10));

        Guid jobId;
        try
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new ScopeBeforeHandlerRequest(), new JobParameters().WithRestart(false));
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the behaviour never started");

            var commands = server.CreateCommandService();
            await (requested == CancellationMode.GracefulFail ? commands.CancelJob(jobId) : commands.DeleteJob(jobId));
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Act
        var loggedBefore = logs.Logs.Count;
        var announcedBefore = transport.Enqueued.Count;
        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");

        // Assert
        await using var context = Fixture.CreateContext();
        var job = await context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .SingleAsync(ct);
        var cancelled = requested == CancellationMode.GracefulFail;
        job.CurrentState.ShouldBe(cancelled ? State.Failed : State.Deleted);
        job.CancellationMode.ShouldBe(CancellationMode.None);
        job.RunId.ShouldBeNull();
        (await context.Set<JobLog>().Where(x => x.JobId == jobId).Where(x => x.Message == NeverStartedHandBack.Message).CountAsync(ct)).ShouldBe(0);
        (await CountedAsync(cancelled ? "stats:failed-cancelled" : "stats:deleted")).ShouldBe(1);
        (await CountedAsync("stats:requeued")).ShouldBe(0);
        transport.Enqueued.Skip(announcedBefore).ShouldBeEmpty();
        WorkerWarnings(logs, loggedBefore).ShouldBeEmpty();
    }

    // The host disposes its services while the worker is still building the handler, before the dispatch began: the
    // handler never ran, so the job goes back to the queue, as when a behaviour before the handler failed.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenAHandlerStillBeingBuilt_WhenTheHostIsGoneBeforeTheDispatch_ThenTheJobGoesBackToTheQueue(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var logs = new CapturingLoggerProvider();
        var server = await StartAsync(useDispatcher, workers: 1, prefetch: 0, barrier, new RecordingTransport(), logs);

        Guid jobId;
        try
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new BuiltAfterStopRequest());
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler was never built");
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Act
        var loggedBefore = logs.Logs.Count;
        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");

        // Assert
        (await StateOfAsync(jobId)).ShouldBe(State.Enqueued);
        await using var context = Fixture.CreateContext();
        (await context.Set<JobLog>().Where(x => x.JobId == jobId).Where(x => x.Exception != null).CountAsync(ct)).ShouldBe(0);
        (await context.Set<ErrorOccurrence>().CountAsync(ct)).ShouldBe(0);
        (await CountedWithPrefixAsync("stats:")).ShouldBe(0);
        WorkerWarnings(logs, loggedBefore).ShouldBeEmpty();
    }

    // On a running host an ObjectDisposedException before the dispatch is an ordinary failure, in both modes: there is
    // no stop to hand the job back for. The dispatcher used to leave the row Processing for stale job recovery, which
    // cost an invisibility timeout and then ran (or failed) the job by its crash policy instead.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenARunningHost_WhenTheHandlerScopeThrowsObjectDisposedBeforeTheDispatch_ThenTheJobFails(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            config =>
            {
                config.UseDispatcher = useDispatcher;
                config.WorkerCount = 1;
            },
            services => services.AddScoped<JobContext>(_ => throw new ObjectDisposedException(nameof(JobContext))));

        // Act
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new UnitRequest(), new JobParameters().WithRetry(0));
        await publisher.SaveChangesAsync(ct);

        // Assert
        await server.WaitForJobState(jobId, State.Failed);
        await using var context = Fixture.CreateContext();
        var failure = await context.Set<JobLog>()
            .Where(x => x.JobId == jobId)
            .Where(x => x.EventType == "Failed")
            .SingleAsync(ct);
        failure.Exception.ShouldNotBeNull();
        failure.Exception.ShouldContain(nameof(ObjectDisposedException));
    }

    // A failed attempt is logged once, the same way in both modes: Warning, with the exception's type and message and
    // no stack (the job's log row stores the trimmed stack, rule 6.26).
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenARunningHost_WhenAHandlerThrows_ThenTheAttemptIsLoggedOnceAtWarningWithoutTheStack(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var logs = new CapturingLoggerProvider();
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            config =>
            {
                config.UseDispatcher = useDispatcher;
                config.WorkerCount = 1;
            },
            services => services.AddSingleton<ILoggerProvider>(logs));

        // Act
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new ThrowExceptionRequest(), new JobParameters().WithRetry(0));
        await publisher.SaveChangesAsync(ct);
        await server.WaitForJobState(jobId, State.Failed);

        // Assert
        var failure = logs.Logs
            .Where(x => x.Message.StartsWith($"Error executing job {jobId}", StringComparison.Ordinal))
            .ShouldHaveSingleItem();
        failure.Level.ShouldBe(LogLevel.Warning);
        failure.Message.ShouldContain(nameof(NotImplementedException));
        failure.Exception.ShouldBeNull();
    }

    // A behaviour decided the job without its handler (a skip) after the host had gone, and disposing the handler
    // scope then throws ObjectDisposedException: the pipeline had returned, so this is not a job that never ran. Both
    // modes keep the outcome the behaviour decided (rule 8.33), never leaving the job Processing for recovery.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenABehaviourThatDecidedWithoutTheHandler_WhenItsScopeFailsToDisposeAfterTheHostIsGone_ThenTheJobIsFinalized(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var logs = new CapturingLoggerProvider();
        var server = await StartAsync(useDispatcher, workers: 1, prefetch: 0, barrier, new RecordingTransport(), logs);

        Guid jobId;
        try
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new SkippedAfterStopRequest(), new JobParameters().WithRetry(0));
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the behaviour never started");
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Act
        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");

        // Assert
        (await StateOfAsync(jobId)).ShouldBe(State.Deleted);
    }

    // An inner behaviour decided a skip without the handler, then an outer one threw ObjectDisposedException before the
    // pipeline returned (the host gone). The decision stands: not left Processing for recovery to run the job anyway.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenASkipDecidedInsideThePipeline_WhenThePipelineThenThrowsAfterTheHostIsGone_ThenTheSkipStands(bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var logs = new CapturingLoggerProvider();
        var server = await StartAsync(useDispatcher, workers: 1, prefetch: 0, barrier, new RecordingTransport(), logs);

        Guid jobId;
        try
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new SkippedThenThrowsAfterStopRequest(), new JobParameters().WithRetry(0));
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the behaviour never started");
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Act
        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");

        // Assert
        (await StateOfAsync(jobId)).ShouldBe(State.Deleted);
    }

    // The same for a limit in Wait mode: the rate limiter reserved a slot (Scheduled), or the mutex requeued the job
    // (Enqueued), before the outer behaviour threw. Left Processing, the slot is lost and recovery runs the job again.
    [TimedTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task GivenAWaitModeLimitHeldTheJobBack_WhenThePipelineThenThrowsAfterTheHostIsGone_ThenItsDecisionStands(bool rateLimit, bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var logs = new CapturingLoggerProvider();
        var server = await StartAsync(useDispatcher, workers: 1, prefetch: 0, barrier, new RecordingTransport(), logs);

        Guid jobId;
        IAsyncDisposable? held = null;
        try
        {
            var publisher = server.CreatePublisher();
            var parameters = new JobParameters().WithRetry(0);
            if (rateLimit)
            {
                parameters = parameters.WithRateLimit("late-limit", 1, TimeSpan.FromHours(1), RateLimitMode.Wait, RateLimitStyle.Sliding);
                var admitted = await publisher.Enqueue(new HeldBackAfterStopRequest(), parameters);
                await publisher.SaveChangesAsync(ct);
                await server.WaitForJobState(admitted, State.Completed);
            }
            else
            {
                parameters = parameters.WithMutex("late-mutex", ConcurrencyMode.Wait);
                held = await server.GetService<IWarpSemaphoreProvider>().TryAcquireAsync(ConcurrencyLockName.For("late-mutex", 1), 1, TimeSpan.Zero, ct);
                held.ShouldNotBeNull();
            }

            jobId = await publisher.Enqueue(new HeldBackAfterStopRequest(), parameters);
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the limit never held the job back");
        }
        finally
        {
            if (held is not null)
            {
                await held.DisposeAsync();
            }

            await server.DisposeAsync();
        }

        // Act
        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");

        // Assert
        (await StateOfAsync(jobId)).ShouldBe(rateLimit ? State.Scheduled : State.Enqueued);
        (await CountedAsync(rateLimit ? "stats:requeued-ratelimit" : "stats:requeued-concurrency")).ShouldBe(1);
        (await CountedAsync("stats:failed")).ShouldBe(0);
    }

    // The circuit breaker writes its group's row after the handler: on a failure when the row does not exist yet
    // (an insert), on a success after earlier failures (a reset), and to settle a probe. Late, none of those writes
    // may take the place of what the handler did.
    [TimedTheory]
    [InlineData(PinnedEnding.Throw, LateCircuit.NoRow, true)]
    [InlineData(PinnedEnding.Throw, LateCircuit.NoRow, false)]
    [InlineData(PinnedEnding.Throw, LateCircuit.Failing, true)]
    [InlineData(PinnedEnding.Throw, LateCircuit.Failing, false)]
    [InlineData(PinnedEnding.Throw, LateCircuit.Probe, true)]
    [InlineData(PinnedEnding.Throw, LateCircuit.Probe, false)]
    [InlineData(PinnedEnding.Complete, LateCircuit.Failing, true)]
    [InlineData(PinnedEnding.Complete, LateCircuit.Failing, false)]
    [InlineData(PinnedEnding.Complete, LateCircuit.Probe, true)]
    [InlineData(PinnedEnding.Complete, LateCircuit.Probe, false)]
    public async Task GivenACircuitBreaker_WhenTheHandlerEndsAfterTheHostIsGone_ThenItsOwnOutcomeIsRecordedAndCounted(PinnedEnding ending, LateCircuit circuit, bool useDispatcher)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await SeedCircuitAsync(circuit);
        var barrier = new BarrierSignal();
        using var release = new ReleaseAtEnd(barrier);
        var logs = new CapturingLoggerProvider();
        var server = await StartAsync(useDispatcher, workers: 1, prefetch: 0, barrier, new RecordingTransport(), logs);

        Guid jobId;
        try
        {
            var publisher = server.CreatePublisher();

            // No retry: the failure is the job's last, so it ends Failed (the test server's breaker is on, threshold 1,000).
            jobId = await publisher.Enqueue(new PinnedEndingRequest { Ending = ending }, new JobParameters().WithRetry(0));
            await publisher.SaveChangesAsync(ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Act
        var loggedBefore = logs.Logs.Count;
        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");

        // Assert
        await using var context = Fixture.CreateContext();
        var failed = ending == PinnedEnding.Throw;
        (await StateOfAsync(jobId)).ShouldBe(failed ? State.Failed : State.Completed);
        var exceptions = await context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .Where(x => x.Exception != null)
            .Select(x => x.Exception!)
            .ToListAsync(ct);
        if (failed)
        {
            exceptions.ShouldHaveSingleItem().ShouldContain("Failed by itself");
            var occurrence = await context.Set<ErrorOccurrence>()
                .AsNoTracking()
                .SingleAsync(ct);
            occurrence.ExceptionType.ShouldBe(typeof(InvalidOperationException).FullName);
        }
        else
        {
            exceptions.ShouldBeEmpty();
        }

        (await CountedAsync(failed ? "stats:failed" : "stats:succeeded")).ShouldBe(1);

        // The handler's own failure is logged as an error; nothing else may be.
        WorkerWarnings(logs, loggedBefore)
            .Where(x => !x.Contains("Failed by itself", StringComparison.Ordinal))
            .ShouldBeEmpty();
        logs.Logs
            .Skip(loggedBefore)
            .Where(x => x.Level >= LogLevel.Warning)
            .Where(x => x.Category.StartsWith("Warp.Core.CircuitBreaker", StringComparison.Ordinal))
            .Select(x => $"{x.Message}{Environment.NewLine}{x.Exception}")
            .ShouldBeEmpty();

        var row = await context.Set<CircuitBreakerState>()
            .AsNoTracking()
            .SingleAsync(ct);
        if (failed)
        {
            // Counted: a probe that failed opens the circuit again, a closed one counts one more failure.
            var seeded = circuit switch
            {
                LateCircuit.Failing => 1,
                LateCircuit.Probe => 3,
                _ => 0,
            };
            row.FailureCount.ShouldBe(seeded + 1);
            row.State.ShouldBe(circuit == LateCircuit.Probe ? CircuitState.Open : CircuitState.Closed);
        }
        else
        {
            row.FailureCount.ShouldBe(0);
            row.State.ShouldBe(CircuitState.Closed);
        }
    }

    private Task<WarpTestServer> StartAsync(bool useDispatcher, int workers, int prefetch, BarrierSignal barrier, RecordingTransport transport, CapturingLoggerProvider logs, TimeSpan? checkInterval = null) =>
        WarpTestServer.StartAsync(
            Fixture,
            config =>
            {
                config.UseDispatcher = useDispatcher;
                config.WorkerCount = workers;
                config.PrefetchCount = prefetch;

                // Before Warp's own behaviours are added, so it wraps them.
                config.Services.AddTransient<IPipelineBehavior<HeldBackAfterStopRequest, Unit>, ThrowAfterADecisionBehaviour>();
                if (checkInterval is { } interval)
                {
                    config.CancellationCheckInterval = interval;
                    config.InvisibilityTimeout = TimeSpan.FromHours(1);
                }
            },
            services =>
            {
                services.AddSingleton(barrier);
                services.AddSingleton<ILoggerProvider>(logs);
                services.AddScoped<DisposesIntoTheStoppedHost>();
                services.Configure<HostOptions>(x => x.ShutdownTimeout = TimeSpan.FromMilliseconds(500));

                // What UseDatabasePush() registers on the sending side, over a transport every provider can run.
                services.AddSingleton<IWarpNotificationTransport>(transport);
                EnqueueNotificationRelay.Register(services);
            });

    // The worker's and its completion writer's own lines: a server task the stop gave up on may log beside them.
    private static List<string> WorkerWarnings(CapturingLoggerProvider logs, int skip) =>
    [
        .. logs.Logs
            .Skip(skip)
            .Where(x => x.Level >= LogLevel.Warning)
            .Where(x => x.Category.StartsWith("Warp.Worker.Warp", StringComparison.Ordinal) || x.Category.StartsWith("Warp.Worker.Completion", StringComparison.Ordinal))
            .Select(x => $"{x.Message}{Environment.NewLine}{x.Exception}"),
    ];

    private Task<State> StateOfAsync(Guid jobId) =>
        Fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == jobId)
            .Select(x => x.CurrentState)
            .SingleAsync(Xunit.TestContext.Current.CancellationToken);

    // The group's row before the job runs: none, two failures below the threshold, or open past its window, so the
    // job takes the probe.
    private async Task SeedCircuitAsync(LateCircuit circuit)
    {
        if (circuit == LateCircuit.NoRow)
        {
            return;
        }

        await using var context = Fixture.CreateContext();
        context.Set<CircuitBreakerState>().Add(new CircuitBreakerState
        {
            GroupKey = nameof(PinnedEndingRequest),
            FailureCount = circuit == LateCircuit.Failing ? 1 : 3,
            LastFailureAt = DateTime.UtcNow.AddMinutes(-5),
            OpenUntil = circuit == LateCircuit.Probe ? DateTime.UtcNow.AddMinutes(-1) : null,
            State = circuit == LateCircuit.Probe ? CircuitState.Open : CircuitState.Closed,
        });
        await context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
    }

    // A test that fails before it lets its handlers go must not leave them pinned: the next reset waits for them.
    private sealed class ReleaseAtEnd : IDisposable
    {
        private readonly BarrierSignal _barrier;

        public ReleaseAtEnd(BarrierSignal barrier) => _barrier = barrier;

        public void Dispose() => _barrier.CanFinish.Release(2);
    }

    // Folded or not: the server tasks may have run before the stop.
    private async Task<long> CountedAsync(string key)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var context = Fixture.CreateContext();
        var rows = await context.Set<Counter>().Where(x => x.Key == key).SumAsync(x => (long)x.Value, ct);
        var folded = await context.Set<Statistic>().Where(x => x.Key == key).SumAsync(x => x.Value, ct);

        return rows + folded;
    }

    private async Task<long> CountedWithPrefixAsync(string prefix)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var context = Fixture.CreateContext();
        var rows = await context.Set<Counter>().Where(x => x.Key.StartsWith(prefix)).SumAsync(x => (long)x.Value, ct);
        var folded = await context.Set<Statistic>().Where(x => x.Key.StartsWith(prefix)).SumAsync(x => x.Value, ct);

        return rows + folded;
    }

    private sealed class RecordingTransport : IWarpNotificationTransport
    {
        private readonly ConcurrentQueue<string?> _finalized = new();

        public IReadOnlyCollection<string?> Finalized => _finalized;

        public ConcurrentQueue<string?> Enqueued { get; } = new();

        public Task ListenerReady => Task.CompletedTask;

        public Task PublishAsync(NotificationKind kind, string? queue, CancellationToken ct)
        {
            // As a real transport does: opening the connection observes the token.
            ct.ThrowIfCancellationRequested();
            if (kind == NotificationKind.JobFinalized)
            {
                _finalized.Enqueue(queue);
            }

            if (kind == NotificationKind.JobEnqueued)
            {
                Enqueued.Enqueue(queue);
            }

            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<Notification> ListenAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;

            yield break;
        }
    }
}
