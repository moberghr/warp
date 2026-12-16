using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Helper;
using Warp.Core.Notifications;
using Warp.Core.Retry;
using Warp.Tests.Fixtures;
using Warp.Tests.Observability;
using Warp.Tests.TestData.Handlers;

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
    public async Task GivenAJobPrefetchedBehindTheHandler_WhenTheHandlerFinishesAfterTheHostIsGone_ThenThatJobIsLeftForRecovery()
    {
        // Dispatcher mode only: the worker goes on to the job waiting in its channel, whose handler cannot be
        // built any more. It never ran, so it must not be written as Failed.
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
        (await StateOfAsync(prefetched)).ShouldBe(State.Processing);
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
        rows.Count(x => x.Exception != null).ShouldBe(ending == PinnedEnding.Throw ? 1 : 0);
        (await CountedAsync(cancelled ? "stats:failed-cancelled" : "stats:deleted")).ShouldBe(1);
    }

    private Task<WarpTestServer> StartAsync(bool useDispatcher, int workers, int prefetch, BarrierSignal barrier, RecordingTransport transport, CapturingLoggerProvider logs, TimeSpan? checkInterval = null) =>
        WarpTestServer.StartAsync(
            Fixture,
            config =>
            {
                config.UseDispatcher = useDispatcher;
                config.WorkerCount = workers;
                config.PrefetchCount = prefetch;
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

    private sealed class RecordingTransport : IWarpNotificationTransport
    {
        private readonly ConcurrentQueue<string?> _finalized = new();

        public IReadOnlyCollection<string?> Finalized => _finalized;

        public Task ListenerReady => Task.CompletedTask;

        public Task PublishAsync(NotificationKind kind, string? queue, CancellationToken ct)
        {
            // As a real transport does: opening the connection observes the token.
            ct.ThrowIfCancellationRequested();
            if (kind == NotificationKind.JobFinalized)
            {
                _finalized.Enqueue(queue);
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
