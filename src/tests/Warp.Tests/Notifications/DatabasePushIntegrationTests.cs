using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.Enums;
using Warp.Core.Notifications;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.Notifications;

// UseDatabasePush end to end, on PostgreSQL (LISTEN/NOTIFY) and SQL Server (Service Broker). Each test
// starts a server whose poll interval is 10s, so work that completes within the waits below (all well
// under 10s) was woken by push, not found by a poll. The wait IS the assertion: it throws on timeout.
[GenerateDatabaseTests(WithPush = true, SerializeInCollection = "HeavyIntegration")]
public abstract class DatabasePushIntegrationTestsBase : IntegrationTestBase
{
    // Service Broker delivers more slowly than NOTIFY; one limit that both meet, half the poll interval.
    private static readonly TimeSpan PushDeadline = TimeSpan.FromSeconds(5);

    private const string OtherHostQueue = "high";

    protected DatabasePushIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedFact]
    public async Task JobEnqueued_WithDispatcherPlusPush_DispatcherPicksUpWithoutPolling()
    {
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = true;
                cfg.PollingInterval = TimeSpan.FromSeconds(10);
                cfg.MaxPollingInterval = TimeSpan.FromSeconds(10);
                cfg.PollingIntervalFactor = 1.0;
                cfg.UseDatabasePush(o => o.ChannelName = "warp_push_it_job");
            });
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new CounterRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        await server.WaitForJobState(jobId, State.Completed, PushDeadline);
    }

    [TimedFact]
    public async Task JobEnqueuedByAnotherHost_WithDispatcherPlusPush_DispatcherPicksUpWithoutPolling()
    {
        // The job is published from a different host (no worker), so the server's in-process signal never
        // fires: only the database notification the publisher's host sends can wake the dispatcher before
        // its 10 s poll. The publisher's host must be running (it sends the notification from a relay).
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = true;
                cfg.PollingInterval = TimeSpan.FromSeconds(10);
                cfg.MaxPollingInterval = TimeSpan.FromSeconds(10);
                cfg.PollingIntervalFactor = 1.0;
                cfg.UseDatabasePush(o => o.ChannelName = "warp_push_it_cross");
            });
        await using var publisherHost = await WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.DisableWorker();
                cfg.UseDatabasePush(o => o.ChannelName = "warp_push_it_cross");
            });

        var publisher = publisherHost.CreatePublisher();
        var jobId = await publisher.Enqueue(new CounterRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        await server.WaitForJobState(jobId, State.Completed, PushDeadline);
    }

    [TimedFact]
    public async Task MessageEnqueued_WithPush_MessageRoutingWakesImmediately()
    {
        // Both the router and the dispatcher have to be woken: the message is routed into a child job,
        // which then has to be picked up, and each of the two would otherwise wait 10s.
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = true;
                cfg.PollingInterval = TimeSpan.FromSeconds(10);
                cfg.MaxPollingInterval = TimeSpan.FromSeconds(10);
                cfg.MessageRoutingInterval = TimeSpan.FromSeconds(10);
                cfg.PollingIntervalFactor = 1.0;
                cfg.UseDatabasePush(o => o.ChannelName = "warp_push_it_msg");
            });
        var publisher = server.CreatePublisher();
        var messageId = await publisher.Publish(new SingleHandlerMessage());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        await server.WaitForCompletion(PushDeadline);

        (await server.GetJob(messageId)).CurrentState.ShouldBe(State.Completed);
    }

    [TimedFact]
    public async Task PushEnabled_WithoutDispatcher_ProcessesWork()
    {
        // UseDispatcher=false + push: there is no dispatcher to wake, but the listener still signals
        // ServerTaskSignals.JobEnqueued, which every bare worker subscribes to (rule 2.9).
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = false;
                cfg.PollingInterval = TimeSpan.FromMilliseconds(200);
                cfg.UseDatabasePush(o => o.ChannelName = "warp_push_it_noDispatch");
            });
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new CounterRequest());
        await publisher.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        await server.WaitForJobState(jobId, State.Completed, PushDeadline);
    }

    [TimedFact]
    public async Task BatchFinishedByAnotherHost_LastJobEndsWithinTheSpacing_OrchestratorCompletesItWithoutItsInterval()
    {
        // The plain job is announced at once, so the batch's job, finished next, has to wait out the spacing. The
        // received notification is asserted too: a sweep of the Orchestrator can complete the batch without one.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var clock = new SignallingTimeProvider();
        var received = Channel.CreateUnbounded<Notification>();
        await using var orchestrating = await StartOrchestratingHostAsync("warp_push_it_batch", received.Writer);
        await using var working = await StartWorkingHostAsync("warp_push_it_batch", new BarrierSignal(), clock);
        var publisher = working.CreatePublisher();
        await publisher.Enqueue(new CounterRequest());
        await publisher.SaveChangesAsync(ct);
        await clock.TimestampRead.Task.WaitAsync(ct);
        var batchPublisher = working.CreateBatchPublisher();
        var batchId = await batchPublisher.StartNew([new CounterRequest()]);
        await batchPublisher.SaveChangesAsync(ct);
        await clock.TimerCreated.Task.WaitAsync(ct);

        clock.Advance(FinalizedNotificationRelay.MinSpacing);

        await WaitForFinalizedAsync(received.Reader, batchId);
        await working.WaitForJobState(batchId, State.Completed, PushDeadline);
    }

    [TimedFact]
    public async Task JobEnqueuedByAnotherHost_WhileFinishedJobsWaitForTheirSpacing_IsPickedUpWithoutPolling()
    {
        // The clock of the spacing never moves, so an enqueue that waited with the finished jobs would never be sent.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        var clock = new SignallingTimeProvider();
        await using var orchestrating = await StartOrchestratingHostAsync("warp_push_it_spaced");
        await using var working = await StartWorkingHostAsync("warp_push_it_spaced", barrier, clock);
        var publisher = working.CreatePublisher();
        await publisher.Enqueue(new BarrierRequest());
        await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(ct);
        await WaitForRunningAsync(barrier, 2);
        await FinishOneAndHoldTheOtherBackAsync(barrier, clock);

        var jobId = await publisher.Enqueue(new CounterRequest(), OtherHostQueue);
        await publisher.SaveChangesAsync(ct);

        await orchestrating.WaitForJobState(jobId, State.Completed, PushDeadline);
    }

    // Runs the Orchestrator, at an interval no test waits for, and only the jobs of its own queue. It has a worker
    // because the Orchestrator comes with one (DisableWorker leaves both out).
    private Task<WarpTestServer> StartOrchestratingHostAsync(string channel, ChannelWriter<Notification>? received = null) =>
        WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.Queues = [OtherHostQueue];
                cfg.PollingInterval = TimeSpan.FromSeconds(10);
                cfg.MaxPollingInterval = TimeSpan.FromSeconds(10);
                cfg.OrchestrationInterval = TimeSpan.FromMinutes(10);
                cfg.UseDatabasePush(o => o.ChannelName = channel);
            },
            services =>
            {
                if (received is null)
                {
                    return;
                }

                var transport = services.Single(x => x.ServiceType == typeof(IWarpNotificationTransport));
                services.Remove(transport);
                services.AddSingleton<IWarpNotificationTransport>(x =>
                    new ReceiveRecordingTransport((IWarpNotificationTransport)transport.ImplementationFactory!(x), received));
            });

    // Runs the jobs in single-worker mode, which announces every finished job, and has no Orchestrator of its own.
    // The spacing of those announcements runs on the test's clock.
    private Task<WarpTestServer> StartWorkingHostAsync(string channel, BarrierSignal barrier, TimeProvider spacingClock) =>
        WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = false;
                cfg.WorkerCount = 2;
                cfg.Queues = ["default"];
                cfg.UseDatabasePush(o => o.ChannelName = channel);
            },
            services =>
            {
                services.AddSingleton(barrier);
                services.Remove(services.Single(x => x.ImplementationType == typeof(Orchestrator<TestContext>)));
                services.Remove(services.Single(x => x.ImplementationType == typeof(FinalizedNotificationRelay)));
                services.AddHostedService(x =>
                    new FinalizedNotificationRelay(x.GetRequiredService<EnqueueAnnouncements>(), x.GetRequiredService<IWarpNotificationTransport>())
                    {
                        SpacingClock = spacingClock,
                    });
            });

    private static async Task WaitForFinalizedAsync(ChannelReader<Notification> received, Guid parentId)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(PushDeadline);
        try
        {
            await received.ReadAllAsync(deadline.Token)
                .Where(x => x.Kind == NotificationKind.JobFinalized)
                .Where(x => x.Queue?.Contains(parentId.ToString("N"), StringComparison.OrdinalIgnoreCase) == true)
                .FirstAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"no JobFinalized notification named the parent {parentId} within {PushDeadline}");
        }
    }

    private static async Task WaitForRunningAsync(BarrierSignal barrier, int count)
    {
        for (var i = 0; i < count; i++)
        {
            (await barrier.Running.WaitAsync(PushDeadline, Xunit.TestContext.Current.CancellationToken)).ShouldBeTrue($"only {i} of {count} handlers started");
        }
    }

    // The relay reads the clock when it takes what it publishes, and starts a timer when it has to wait.
    private static async Task FinishOneAndHoldTheOtherBackAsync(BarrierSignal barrier, SignallingTimeProvider clock)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        barrier.CanFinish.Release();
        await clock.TimestampRead.Task.WaitAsync(ct);
        barrier.CanFinish.Release();
        await clock.TimerCreated.Task.WaitAsync(ct);
    }

    // The real transport, with everything its listener receives written down before the server sees it.
    private sealed class ReceiveRecordingTransport(IWarpNotificationTransport inner, ChannelWriter<Notification> received) : IWarpNotificationTransport
    {
        public Task ListenerReady => inner.ListenerReady;

        public Task PublishAsync(NotificationKind kind, string? queue, CancellationToken ct) => inner.PublishAsync(kind, queue, ct);

        public async IAsyncEnumerable<Notification> ListenAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var notification in inner.ListenAsync(ct))
            {
                received.TryWrite(notification);

                yield return notification;
            }
        }
    }
}
