using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Handlers;
using Warp.Core.Handlers.Generated;
using Warp.Core.Notifications;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.Observability;
using Warp.Tests.TestData.Handlers;
using Warp.Worker;

namespace Warp.Tests.Worker;

// A claim commits its rows as Processing, one statement per queue (rule 6.9). A stop during a claim ends it only where
// nothing committed is lost (the provider's contract, ClaimCancellationTestsBase): between two queues' statements it
// returns what it took so far, and a statement and the read of its rows run to their end. The workers must then not
// leave what the claim returned Processing with nobody knowing it: the dispatcher unclaims the rows no worker received,
// and only rows this claim still holds; the single worker runs its job. The stop is pinned by a claim that runs the
// provider's own statements, queue by queue, and stops the host after the first, as the provider's loop sees it.
[GenerateDatabaseTests]
public abstract class ClaimDuringStopTestsBase : IAsyncLifetime
{
    private static readonly Guid ServerId = Guid.NewGuid();
    private static readonly Guid WorkerId = Guid.NewGuid();
    private static readonly string TypeUnit = typeof(UnitRequest).AssemblyQualifiedName!;

    private readonly IDatabaseFixture _fixture;

    protected ClaimDuringStopTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.ResetAsync();

        await using var ctx = _fixture.CreateContext();
        ctx.Set<Server>().Add(new Server { Id = ServerId, StartedTime = DateTime.UtcNow, LastHeartbeatTime = DateTime.UtcNow, ServiceCount = 1 });
        ctx.Set<Warp.Core.Data.Entities.Worker>().Add(new Warp.Core.Data.Entities.Worker { Id = WorkerId, ServerId = ServerId, StartedTime = DateTime.UtcNow, LastHeartbeatTime = DateTime.UtcNow });
        await ctx.SaveChangesAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task ExecuteAsync_StoppedBetweenTwoQueuesClaims_PutsTheClaimedJobBack()
    {
        var first = await SeedJobAsync("a");
        var second = await SeedJobAsync("b");
        var stop = new StopDuringClaim(betweenQueues: true);

        await using var provider = BuildDispatcherServices(stop);
        using var dispatcher = CreateDispatcher(provider, ["a", "b"]);
        stop.Stops(() => dispatcher.StopAsync(CancellationToken.None));

        // Act
        await dispatcher.StartAsync(CancellationToken.None);
        stop.HostStarted();
        await stop.Stopped.WaitAsync(Ct);

        // Assert: the claim ended after the first queue's statement, and neither job is left Processing.
        stop.QueuesClaimed.ShouldBe(["a"]);
        await AssertEnqueuedAsync(first);
        await AssertEnqueuedAsync(second);
        dispatcher.Availability.Outstanding.ShouldBe(0);
    }

    [TimedFact]
    public async Task ExecuteAsync_StoppedWhileTheClaimsRowsAreRead_PutsTheClaimedJobBack()
    {
        var job = await SeedJobAsync("a");
        var stop = new StopDuringClaim(betweenQueues: false);

        await using var provider = BuildDispatcherServices(stop);
        using var dispatcher = CreateDispatcher(provider, ["a"]);
        stop.Stops(() => dispatcher.StopAsync(CancellationToken.None));

        // Act
        await dispatcher.StartAsync(CancellationToken.None);
        stop.HostStarted();
        await stop.Stopped.WaitAsync(Ct);

        // Assert
        await AssertEnqueuedAsync(job);
        dispatcher.Availability.Outstanding.ShouldBe(0);
    }

    [TimedFact]
    public async Task ExecuteAsync_StoppedWhileHandingOver_AnnouncesEachQueueItPutJobsBackOnOnce()
    {
        // Rule 6.3: a row modified into Enqueued is announced by its writer, or it waits out another server's backoff.
        var jobs = new[] { await SeedJobAsync("a"), await SeedJobAsync("a"), await SeedJobAsync("b") };
        var stop = new StopDuringClaim(betweenQueues: false);
        var transport = new RecordingTransport();
        var signals = new ServerTaskSignals<TestContext>();
        var woken = new ConcurrentQueue<string>();
        using var a = signals.SubscribeJobEnqueued(["a"], () => woken.Enqueue("a"));
        using var b = signals.SubscribeJobEnqueued(["b"], () => woken.Enqueue("b"));

        await using var provider = BuildDispatcherServices(stop);
        using var dispatcher = CreateDispatcher(provider, ["a", "b"], workerCount: 3, signals: signals, transport: transport);
        stop.Stops(() => dispatcher.StopAsync(CancellationToken.None));

        // Act
        await dispatcher.StartAsync(CancellationToken.None);
        stop.HostStarted();
        await stop.Stopped.WaitAsync(Ct);

        // Assert: every job is back, and each queue is announced once, here and to the other servers.
        foreach (var job in jobs)
        {
            await AssertEnqueuedAsync(job);
        }

        transport.Enqueued.Order(StringComparer.Ordinal).ShouldBe(["a", "b"]);
        woken.Order(StringComparer.Ordinal).ShouldBe(["a", "b"]);
    }

    [TimedFact]
    public async Task ExecuteAsync_StoppedAfterAnotherRunTookTheClaimedJob_AnnouncesNothing()
    {
        var job = await SeedJobAsync("a");
        var stop = new StopDuringClaim(betweenQueues: false)
        {
            AfterClaim = id => TakeOverAsync(id, Guid.NewGuid()),
        };
        var transport = new RecordingTransport();

        await using var provider = BuildDispatcherServices(stop);
        using var dispatcher = CreateDispatcher(provider, ["a"], transport: transport);
        stop.Stops(() => dispatcher.StopAsync(CancellationToken.None));

        // Act
        await dispatcher.StartAsync(CancellationToken.None);
        stop.HostStarted();
        await stop.Stopped.WaitAsync(Ct);

        // Assert: the unclaim put nothing back, so there is nothing to announce.
        await using var assert = _fixture.CreateContext();
        (await assert.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == job, Ct)).CurrentState.ShouldBe(State.Processing);
        transport.Enqueued.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task ExecuteAsync_StoppedAfterAnotherRunTookTheClaimedJob_LeavesItToThatRun()
    {
        var job = await SeedJobAsync("a");
        var otherRun = Guid.NewGuid();
        var stop = new StopDuringClaim(betweenQueues: false)
        {
            // As stale recovery and another server's claim would leave it, between this claim and its unclaim.
            AfterClaim = id => TakeOverAsync(id, otherRun),
        };
        var logs = new CapturingLoggerProvider();

        await using var provider = BuildDispatcherServices(stop);
        using var dispatcher = CreateDispatcher(provider, ["a"], new CapturingLoggerFactory(logs).CreateLogger<WarpDispatcher<TestContext>>());
        stop.Stops(() => dispatcher.StopAsync(CancellationToken.None));

        // Act
        await dispatcher.StartAsync(CancellationToken.None);
        stop.HostStarted();
        await stop.Stopped.WaitAsync(Ct);

        // Assert: the other run's row is untouched, and an unclaim that matched nothing is not an error.
        await using var assert = _fixture.CreateContext();
        var row = await assert.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == job, Ct);
        row.CurrentState.ShouldBe(State.Processing);
        row.RunId.ShouldBe(otherRun);
        logs.Logs.ShouldNotContain(x => x.Level >= LogLevel.Warning);
        dispatcher.Availability.Outstanding.ShouldBe(0);
    }

    [TimedFact]
    public async Task ExecuteAsync_StoppedAfterAnOlderServerClaimedTheJobWithItsRunId_LeavesItToThatServer()
    {
        // A server from before the run id, in a rolling deploy, recovers and claims a row without changing its run id:
        // only the worker id says the row is no longer this claim's.
        var job = await SeedJobAsync("a");
        var olderWorker = Guid.NewGuid();
        var stop = new StopDuringClaim(betweenQueues: false)
        {
            AfterClaim = id => ClaimedByAsync(id, olderWorker),
        };

        await using var provider = BuildDispatcherServices(stop);
        using var dispatcher = CreateDispatcher(provider, ["a"]);
        stop.Stops(() => dispatcher.StopAsync(CancellationToken.None));

        // Act
        await dispatcher.StartAsync(CancellationToken.None);
        stop.HostStarted();
        await stop.Stopped.WaitAsync(Ct);

        // Assert
        await using var assert = _fixture.CreateContext();
        var row = await assert.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == job, Ct);
        row.CurrentState.ShouldBe(State.Processing);
        row.CurrentWorkerId.ShouldBe(olderWorker);
        dispatcher.Availability.Outstanding.ShouldBe(0);
    }

    [TimedFact]
    public async Task GetAndProcessJob_StoppedWhileTheClaimsRowIsRead_RunsTheClaimedJob()
    {
        // Single-worker mode is the one under test, not the dispatcher (rule 6.1).
        var job = await SeedJobAsync("default");
        using var stopping = new CancellationTokenSource();
        var stop = new StopDuringClaim(betweenQueues: false);
        stop.Stops(stopping.CancelAsync);
        stop.HostStarted();

        var worker = CreateWorker(stop);

        // Act
        await worker.GetAndProcessJob(stopping.Token);

        // Assert: the job a claim took as the host stopped runs, as one claimed a moment earlier does.
        await using var assert = _fixture.CreateContext();
        var row = await assert.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == job, Ct);
        row.CurrentState.ShouldBe(State.Completed);
        row.RunId.ShouldBeNull();
    }

    private async Task<Guid> SeedJobAsync(string queue)
    {
        var id = Guid.NewGuid();
        await using var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(new Job
        {
            Id = id,
            Kind = JobKind.Job,
            CurrentState = State.Enqueued,
            Type = TypeUnit,
            Message = JsonSerializer.Serialize(new UnitRequest()),
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = queue,
        });
        await ctx.SaveChangesAsync(Ct);

        return id;
    }

    private async Task TakeOverAsync(Guid jobId, Guid runId)
    {
        await using var ctx = _fixture.CreateContext();
        await ctx.Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.RunId, runId), Ct);
    }

    private async Task ClaimedByAsync(Guid jobId, Guid workerId)
    {
        await using var ctx = _fixture.CreateContext();
        await ctx.Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.CurrentWorkerId, workerId), Ct);
    }

    private async Task AssertEnqueuedAsync(Guid jobId)
    {
        await using var assert = _fixture.CreateContext();
        var row = await assert.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, Ct);
        row.CurrentState.ShouldBe(State.Enqueued);
        row.CurrentWorkerId.ShouldBeNull();
        row.LastKeepAlive.ShouldBeNull();
        row.RunId.ShouldBeNull();
    }

    // The provider's own claim, with the stop in between its statements.
    private Mock<IWarpSqlQueries<TestContext>> ClaimQueries(StopDuringClaim stop)
    {
        var real = TestTasks.QueriesFor(_fixture.CreateContext());
        var queries = new Mock<IWarpSqlQueries<TestContext>>();
        queries
            .Setup(x => x.ClaimEnqueuedJobsAsync(
                It.IsAny<DbContext>(),
                It.IsAny<string[]>(),
                It.IsAny<Guid>(),
                It.IsAny<DateTime>(),
                It.IsAny<int>(),
                It.IsAny<ClaimWatermark?>(),
                It.IsAny<CancellationToken>()))
            .Returns<DbContext, string[], Guid, DateTime, int, ClaimWatermark?, CancellationToken>((context, queues, workerId, now, limit, watermark, ct) =>
                stop.ClaimAsync(real, context, queues, workerId, now, limit, watermark, ct));
        queries
            .Setup(x => x.RenewRunningJobsAndReportAsync(
                It.IsAny<DbContext>(),
                It.IsAny<IReadOnlyList<JobRunOwner>>(),
                It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .Returns<DbContext, IReadOnlyList<JobRunOwner>, DateTime, CancellationToken>((context, runs, now, ct) =>
                real.RenewRunningJobsAndReportAsync(context, runs, now, ct));

        return queries;
    }

    private ServiceProvider BuildDispatcherServices(StopDuringClaim stop)
    {
        var services = new ServiceCollection();
        services.AddSingleton(ClaimQueries(stop).Object);
        services.AddScoped<TestContext>(_ => _fixture.CreateContext());
        services.AddTestServerContext<TestContext>();

        return services.BuildServiceProvider();
    }

    private static WarpDispatcher<TestContext> CreateDispatcher(
        ServiceProvider provider,
        string[] queues,
        ILogger<WarpDispatcher<TestContext>>? logger = null,
        int workerCount = 2,
        ServerTaskSignals<TestContext>? signals = null,
        IWarpNotificationTransport? transport = null) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            logger ?? NullLogger<WarpDispatcher<TestContext>>.Instance,
            Options.Create(new WarpServerConfiguration()),
            new WorkerGroupConfiguration
            {
                // Room for every job, and no worker reading: the hand-over is what the stop cancels.
                WorkerCount = workerCount,
                PrefetchCount = 0,
                Queues = queues,
                PollingInterval = TimeSpan.FromMilliseconds(10),
                MaxPollingInterval = TimeSpan.FromSeconds(30),
                PollingIntervalFactor = 2.0,
            },
            TimeProvider.System,
            new PauseStateHolder(),
            Guid.NewGuid(),
            new DispatcherRegistry(),
            signals ?? new ServerTaskSignals<TestContext>(),
            transport ?? TestTasks.NullTransport);

    private WarpWorkerService<TestContext> CreateWorker(StopDuringClaim stop)
    {
        var queues = new[] { "default" };
        var services = new ServiceCollection();
        services.AddWarpMediator();
        services.AddLogging();
        services.AddScoped<TestContext>(_ => _fixture.CreateContext());
        services.AddTestServerContext<TestContext>();
        services.AddSingleton<CounterService>();
        services.AddScoped<JobContext>();
        services.AddScoped<IJobContext>(x => x.GetRequiredService<JobContext>());
        services.TryAddSingleton(TimeProvider.System);

        var workerConfig = new OptionsWrapper<WarpServerConfiguration>(new WarpServerConfiguration
        {
            WorkerCount = 1,
            ServerId = ServerId,
            Queues = queues,
        });
        services.AddSingleton<IOptions<WarpServerConfiguration>>(workerConfig);
        services.AddSingleton<IOptions<WarpConfiguration>>(workerConfig);

        var provider = services.BuildServiceProvider();

        return new WarpWorkerService<TestContext>(
            WorkerId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WarpWorkerService<TestContext>>.Instance,
            workerConfig,
            new WorkerGroupConfiguration { WorkerCount = 1, Queues = queues },
            TimeProvider.System,
            ClaimQueries(stop).Object,
            TestTasks.NullTransport,
            TestTasks.NullSignals,
            new WarpCounterBuffer());
    }

    // Runs the claim as the provider does: one queue's statement after another, the token looked at only between them
    // (a cancelled claim returns what it took), and stops the host after the first statement has committed: before the
    // next queue's statement, or (one queue) before its rows are handed back. The first claim only.
    // The stop waits for the host's StartAsync to have returned: BackgroundService.StartAsync starts ExecuteAsync with
    // Task.Run and stores the task after, and a StopAsync that runs before the store returns without cancelling.
    private sealed class StopDuringClaim(bool betweenQueues)
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Func<Task>? _stop;
        private int _claims;

        public List<string> QueuesClaimed { get; } = [];

        public Task Stopped => _stopped.Task;

        public Func<Guid, Task>? AfterClaim { get; init; }

        public void Stops(Func<Task> stop) => _stop = stop;

        public void HostStarted() => _started.TrySetResult();

        public async Task<List<Job>> ClaimAsync(IWarpSqlQueries<TestContext> real, DbContext context, string[] queues, Guid workerId, DateTime now, int limit, ClaimWatermark? watermark, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _claims) > 1)
            {
                return [];
            }

            var claimed = new List<Job>();
            foreach (var queue in queues.Order(StringComparer.Ordinal))
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                claimed.AddRange(await real.ClaimEnqueuedJobsAsync(context, [queue], workerId, now, limit - claimed.Count, watermark, ct));
                QueuesClaimed.Add(queue);
                if (betweenQueues && QueuesClaimed.Count == 1)
                {
                    await StopAsync(ct);
                }
            }

            foreach (var job in claimed)
            {
                await (AfterClaim?.Invoke(job.Id) ?? Task.CompletedTask);
            }

            if (!betweenQueues)
            {
                await StopAsync(ct);
            }

            return claimed;
        }

        // Cancels the host's token now; the stop itself ends once the loop has. Not awaited here: the loop is inside this
        // claim. A stop that did not cancel the claim's token fails the test at Stopped rather than letting the claim go on.
        private async Task StopAsync(CancellationToken claim)
        {
            await _started.Task.WaitAsync(Ct);
            var stopping = _stop!();
            if (!claim.IsCancellationRequested)
            {
                _stopped.TrySetException(new InvalidOperationException("The stop did not cancel the claim's token."));
            }

            _ = stopping.ContinueWith(x => _stopped.TrySetResult(), TaskScheduler.Default);
        }
    }

    private sealed class RecordingTransport : IWarpNotificationTransport
    {
        public ConcurrentQueue<string?> Enqueued { get; } = new();

        public Task ListenerReady => Task.CompletedTask;

        public Task PublishAsync(NotificationKind kind, string? queue, CancellationToken ct)
        {
            // As a real transport does: opening the connection observes the token.
            ct.ThrowIfCancellationRequested();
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
