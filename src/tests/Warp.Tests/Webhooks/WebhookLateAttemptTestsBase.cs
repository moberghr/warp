using System.Net;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Webhooks;
using Warp.Tests.Fixtures;
using Warp.Tests.Observability;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Webhooks;

/// <summary>
/// A webhook attempt whose subscriber answers after the host has stopped and disposed its services (#446): the
/// executor's outcome write runs on the handler scope's context, made before the stop.
/// </summary>
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class WebhookLateAttemptTestsBase : IntegrationTestBase
{
    private const string Group = "orders";

    protected WebhookLateAttemptTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    // The subscriber answers after the host had gone. A 200 is written Delivered, so the stuck-delivery sweep does not
    // send the event a second time; a 500 with retries left keeps its retry time for the sweep.
    [TimedTheory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Attempt_SubscriberAnswersAfterTheHostIsGone_ItsOutcomeIsRecorded(bool useDispatcher, bool succeeds)
    {
        var (delivery, warnings) = await RunLateAttemptAsync(
            useDispatcher,
            succeeds ? HttpStatusCode.OK : HttpStatusCode.InternalServerError,
            succeeds ? [] : [TimeSpan.FromHours(1)],
            trackEndpointHealth: false,
            endpointRowExists: false);

        delivery.AttemptCount.ShouldBe(1);
        if (succeeds)
        {
            delivery.Status.ShouldBe(WebhookDeliveryStatus.Delivered, warnings);
            delivery.NextAttemptAt.ShouldBeNull();
        }
        else
        {
            // Staging the retry job runs the publish pipeline, which resolves from the disposed provider, so the outcome
            // is not written: the row stays Pending under the retry time the claim stamped, and the stuck-delivery sweep
            // sends the retry once that time plus WebhookStuckDeliveryGrace has passed. Late, not lost, not doubled.
            delivery.Status.ShouldBe(WebhookDeliveryStatus.Pending);
            delivery.NextAttemptAt.ShouldNotBeNull();
            delivery.NextAttemptAt.Value.ShouldBeGreaterThan(DateTime.UtcNow.AddMinutes(30));
        }
    }

    // A tracked delivery's last attempt fails after the host had gone. Its endpoint row cannot be created any more (no
    // scope), but the outcome is still written: Parked when the row was there, Exhausted when it was not. Never left
    // Pending, which the stuck-delivery sweep would POST again.
    [TimedTheory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task TrackedLastAttempt_FailsAfterTheHostIsGone_IsSettledNotResent(bool useDispatcher, bool endpointRowExists)
    {
        var (delivery, warnings) = await RunLateAttemptAsync(
            useDispatcher,
            HttpStatusCode.InternalServerError,
            [],
            trackEndpointHealth: true,
            endpointRowExists);

        delivery.AttemptCount.ShouldBe(1);
        delivery.Status.ShouldBe(endpointRowExists ? WebhookDeliveryStatus.Parked : WebhookDeliveryStatus.Exhausted, warnings);

        // Set on the Exhausted row: its callback is owed (the pair StaleJobRecovery looks for).
        delivery.ExhaustedCallbackPending.ShouldBe(!endpointRowExists);
        delivery.NextAttemptAt.HasValue.ShouldBe(!endpointRowExists);
    }

    // The last attempt fails after the host had gone: its exhausted callback would resolve from the disposed services, so
    // it stays owed, and the recovery task of a server started later has it run there, once, without another POST.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateExhaustion_ServerStartedLater_RunsTheOwedCallback(bool useDispatcher)
    {
        var observed = new ObservedStatusRecorder();
        var (delivery, warnings) = await RunLateAttemptAsync(
            useDispatcher,
            HttpStatusCode.InternalServerError,
            [],
            trackEndpointHealth: false,
            endpointRowExists: false,
            observed: observed);

        delivery.Status.ShouldBe(WebhookDeliveryStatus.Exhausted, warnings);
        delivery.ExhaustedCallbackPending.ShouldBeTrue();
        delivery.NextAttemptAt.ShouldNotBeNull();
        observed.For(delivery.Id).ShouldBeNull();

        // Act: a live server, whose own StaleJobRecovery does the rest.
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: cfg =>
            {
                cfg.Queues = ["default"];
                cfg.AddWebhooks(w => w.OnDeliveryExhausted<StatusObservingExhaustedHandler>());
            },
            configureServices: services =>
            {
                services.AddSingleton(observed);
                services.AddHttpClient(WebhookConstants.AdapterName)
                    .ConfigurePrimaryHttpMessageHandler(() => new StubWebhookHandler(HttpStatusCode.OK));
            });
        await WarpTestServer.WaitUntil(
            async () => !await server.CreateContext().Set<WebhookDelivery>()
                .Where(x => x.Id == delivery.Id)
                .Select(x => x.ExhaustedCallbackPending)
                .SingleAsync(Ct),
            timeout: TimeSpan.FromSeconds(5),
            ct: Ct);

        // Assert
        observed.For(delivery.Id).ShouldBe(WebhookDeliveryStatus.Exhausted);
        var settled = await server.CreateContext().Set<WebhookDelivery>()
            .AsNoTracking()
            .Where(x => x.Id == delivery.Id)
            .SingleAsync(Ct);
        settled.Status.ShouldBe(WebhookDeliveryStatus.Exhausted);
        settled.AttemptCount.ShouldBe(1);
        settled.NextAttemptAt.ShouldBeNull();
    }

    // While the attempt outlives its host, the stuck-delivery sweep has started a later attempt (it claimed attempt 2).
    // The first attempt's late failure must not settle the delivery: the later attempt owns the outcome now.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateAttempt_ALaterAttemptWasClaimedMeanwhile_DoesNotSettleTheDelivery(bool useDispatcher)
    {
        var (delivery, _) = await RunLateAttemptAsync(
            useDispatcher,
            HttpStatusCode.InternalServerError,
            [],
            trackEndpointHealth: false,
            endpointRowExists: false,
            whilePinnedAfterTheStop: async deliveryId =>
            {
                await using var context = Fixture.CreateContext();
                await context.Set<WebhookDelivery>()
                    .Where(x => x.Id == deliveryId)
                    .ExecuteUpdateAsync(x => x.SetProperty(p => p.AttemptCount, 2), Ct);
            });

        delivery.Status.ShouldBe(WebhookDeliveryStatus.Pending);
        delivery.AttemptCount.ShouldBe(2);
        delivery.LastStatusCode.ShouldBeNull();
    }

    // Cancelled and redelivered while the first attempt is still out: the redelivered attempt has number 1 again. The old
    // attempt's late failure must not settle it.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateAttempt_RedeliveredAttemptHasTheSameNumber_DoesNotSettleTheDelivery(bool useDispatcher)
    {
        var (delivery, _) = await RunLateAttemptAsync(
            useDispatcher,
            HttpStatusCode.InternalServerError,
            [],
            trackEndpointHealth: false,
            endpointRowExists: false,
            whilePinnedAfterTheStop: async deliveryId =>
            {
                var commands = new WebhookCommandService<TestContext>(
                    Fixture.CreateContext(),
                    TimeProvider.System,
                    Options.Create(new WarpConfiguration()),
                    [new NoOpRedeliveryEnqueuer()]);
                (await commands.Cancel(deliveryId, Ct)).ShouldBe(WebhookCancelResult.Cancelled);
                (await commands.Redeliver(deliveryId, Ct)).ShouldBe(WebhookRedeliveryResult.Enqueued);

                await using var context = Fixture.CreateContext();
                var redelivered = await context.Set<WebhookDelivery>()
                    .AsNoTracking()
                    .Where(x => x.Id == deliveryId)
                    .SingleAsync(Ct);
                (await ExecuteWebhookDeliveryHandler<TestContext>.TryClaimAttemptAsync(
                    context, deliveryId, redelivered.AttemptCount, redelivered.ExpireAt, DateTime.UtcNow, Ct)).ShouldBeTrue();
            });

        delivery.Status.ShouldBe(WebhookDeliveryStatus.Pending);
        delivery.AttemptCount.ShouldBe(1);
        delivery.LastStatusCode.ShouldBeNull();
    }

    // The stuck-delivery sweep has queued a new attempt (it moves NextAttemptAt) but none has started: the late 2xx is
    // still this attempt's to record, or the queued one would send a delivered event again.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateAttempt_SweepQueuedAnAttemptThatHasNotStarted_IsStillRecorded(bool useDispatcher)
    {
        var (delivery, warnings) = await RunLateAttemptAsync(
            useDispatcher,
            HttpStatusCode.OK,
            [],
            trackEndpointHealth: false,
            endpointRowExists: false,
            whilePinnedAfterTheStop: async deliveryId =>
            {
                await using var context = Fixture.CreateContext();
                await context.Set<WebhookDelivery>()
                    .Where(x => x.Id == deliveryId)
                    .ExecuteUpdateAsync(x => x.SetProperty(p => p.NextAttemptAt, DateTime.UtcNow.AddMinutes(10)), Ct);
            });

        delivery.Status.ShouldBe(WebhookDeliveryStatus.Delivered, warnings);
    }

    private async Task<(WebhookDelivery Delivery, string Warnings)> RunLateAttemptAsync(
        bool useDispatcher,
        HttpStatusCode status,
        IReadOnlyList<TimeSpan> retrySchedule,
        bool trackEndpointHealth,
        bool endpointRowExists,
        Func<Guid, Task>? whilePinnedAfterTheStop = null,
        ObservedStatusRecorder? observed = null)
    {
        if (endpointRowExists)
        {
            await using var seed = Fixture.CreateContext();
            seed.Set<WebhookEndpoint>().Add(new WebhookEndpoint { Name = Group, State = WebhookEndpointState.Healthy, CreatedAt = DateTime.UtcNow });
            await seed.SaveChangesAsync(Ct);
        }

        var barrier = new BarrierSignal();
        var logs = new CapturingLoggerProvider();
        var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: cfg =>
            {
                cfg.UseDispatcher = useDispatcher;
                cfg.WorkerCount = 1;
                cfg.PrefetchCount = 0;
                cfg.Queues = ["default"];
                cfg.AddWebhooks(w =>
                {
                    w.TrackEndpointHealth = trackEndpointHealth;
                    w.OnDeliveryExhausted<StatusObservingExhaustedHandler>();
                });
            },
            configureServices: services =>
            {
                services.AddSingleton<ILoggerProvider>(logs);
                services.AddSingleton(observed ?? new ObservedStatusRecorder());
                services.Configure<HostOptions>(x => x.ShutdownTimeout = TimeSpan.FromMilliseconds(500));
                services.AddHttpClient(WebhookConstants.AdapterName)
                    .ConfigurePrimaryHttpMessageHandler(() => new PinnedHandler(barrier, status));
            });

        Guid deliveryId;
        try
        {
            using var scope = server.GetService<IServiceScopeFactory>().CreateScope();
            deliveryId = await scope.ServiceProvider.GetRequiredService<IWebhookDispatcher>().SendAsync(
                new WebhookSend
                {
                    Url = "https://example.test/hook",
                    EventType = "order.created",
                    Payload = "{\"order\":42}",
                    Group = Group,
                    RetrySchedule = retrySchedule,
                },
                Ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the attempt never reached the subscriber");
        }
        catch
        {
            barrier.CanFinish.Release();
            await server.DisposeAsync();

            throw;
        }

        try
        {
            await server.DisposeAsync();
            if (whilePinnedAfterTheStop is not null)
            {
                await whilePinnedAfterTheStop(deliveryId);
            }
        }
        catch
        {
            // The pinned attempt waits without a token: let it go, or its worker outlives the test.
            barrier.CanFinish.Release();

            throw;
        }

        // Act
        var loggedBefore = logs.Logs.Count;
        barrier.CanFinish.Release();
        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the orphaned worker did not finish");

        var delivery = await Fixture.CreateContext().Set<WebhookDelivery>()
            .AsNoTracking()
            .Where(x => x.Id == deliveryId)
            .SingleAsync(Ct);
        var warnings = string.Join(Environment.NewLine, logs.Logs.Skip(loggedBefore).Where(x => x.Level >= LogLevel.Warning).Select(x => $"{x.Message} {x.Exception}"));

        return (delivery, warnings);
    }

    /// <summary>Holds the response until the test lets it go, then answers with the status it was given.</summary>
    private sealed class PinnedHandler : HttpMessageHandler
    {
        private readonly BarrierSignal _barrier;
        private readonly HttpStatusCode _status;

        public PinnedHandler(BarrierSignal barrier, HttpStatusCode status)
        {
            _barrier = barrier;
            _status = status;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _barrier.Running.Release();
            await _barrier.CanFinish.WaitAsync(CancellationToken.None);
            _barrier.CanFinish.Release();

            return new HttpResponseMessage(_status);
        }
    }
}
