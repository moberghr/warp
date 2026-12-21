using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Notifiers;
using Warp.Core.Webhooks;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Webhooks;

/// <summary>
/// A delivery whose attempts keep losing their worker (#582). The claim commits before the send, so each lost run has
/// spent its number; past the schedule plus one resend, the executor ends the delivery Exhausted without sending.
/// </summary>
[GenerateDatabaseTests]
public abstract class WebhookLostAttemptTestsBase : IntegrationTestBase
{
    private const string Group = "orders";

    private readonly CountingWebhookHandler _calls = new();
    private readonly ExhaustedCallRecorder _exhausted = new();
    private readonly NotifierEventRecorder _events = new();

    protected WebhookLostAttemptTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    // Schedule of one retry: attempts 1 and 2 are the schedule, 3 is the one resend, so a delivery that has claimed 3
    // ends without a fourth send.
    [TimedFact]
    public async Task Execute_AttemptsPastTheScheduleAndTheResend_ExhaustedWithoutSending()
    {
        await using var server = await StartServerAsync();
        var deliveryId = await SeedPendingAsync(server, attemptCount: 3, trackEndpointHealth: false);

        var jobId = await RunExecutorAsync(server, deliveryId);

        await server.WaitForJobState(jobId, State.Completed);
        _calls.Count.ShouldBe(0);
        var delivery = await GetDeliveryAsync(server, deliveryId);
        delivery.Status.ShouldBe(WebhookDeliveryStatus.Exhausted);
        delivery.AttemptCount.ShouldBe(3);
        delivery.NextAttemptAt.ShouldBeNull();
        delivery.ExhaustedCallbackPending.ShouldBeFalse();
        _exhausted.CountFor(deliveryId).ShouldBe(1);
        _events.Events.ShouldContain(x => x.DeliveryId == deliveryId && x.AttemptCount == 3);
    }

    [TimedFact]
    public async Task Execute_OneResendLeft_SendsAsBefore()
    {
        await using var server = await StartServerAsync();
        var deliveryId = await SeedPendingAsync(server, attemptCount: 2, trackEndpointHealth: false);

        var jobId = await RunExecutorAsync(server, deliveryId);

        await server.WaitForJobState(jobId, State.Completed);
        _calls.Count.ShouldBe(1);
        var delivery = await GetDeliveryAsync(server, deliveryId);
        delivery.Status.ShouldBe(WebhookDeliveryStatus.Delivered);
        delivery.AttemptCount.ShouldBe(3);
        _exhausted.CountFor(deliveryId).ShouldBe(0);
    }

    // A tracked final failure parks; a lost worker is no failure of the endpoint, so this ending never parks and leaves
    // the endpoint as it was.
    [TimedFact]
    public async Task Execute_TrackedEndpointPastTheResend_ExhaustedAndEndpointUntouched()
    {
        await using var server = await StartServerAsync();
        var ctx = server.CreateContext();
        ctx.Set<WebhookEndpoint>().Add(new WebhookEndpoint { Name = Group, State = WebhookEndpointState.Healthy, CreatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync(Ct);
        var deliveryId = await SeedPendingAsync(server, attemptCount: 3, trackEndpointHealth: true);

        var jobId = await RunExecutorAsync(server, deliveryId);

        await server.WaitForJobState(jobId, State.Completed);
        _calls.Count.ShouldBe(0);
        (await GetDeliveryAsync(server, deliveryId)).Status.ShouldBe(WebhookDeliveryStatus.Exhausted);
        _exhausted.CountFor(deliveryId).ShouldBe(1);
        var endpoint = await server.CreateContext().Set<WebhookEndpoint>()
            .AsNoTracking()
            .Where(x => x.Name == Group)
            .FirstAsync(Ct);
        endpoint.State.ShouldBe(WebhookEndpointState.Healthy);
        endpoint.FailingSince.ShouldBeNull();
        endpoint.LastFailureAt.ShouldBeNull();
    }

    private Task<WarpTestServer> StartServerAsync()
    {
        return WarpTestServer.StartAsync(
            Fixture,
            configure: cfg =>
            {
                cfg.Queues = ["default"];
                cfg.AddWebhooks(w => w.OnDeliveryExhausted<CountingExhaustedHandler>());
            },
            configureServices: services =>
            {
                services.AddSingleton(_exhausted);
                services.AddSingleton(_events);
                services.AddSingleton<IWarpNotifier>(sp => new RecordingNotifier(sp.GetRequiredService<NotifierEventRecorder>()));
                services.AddHttpClient("warp-webhooks")
                    .ConfigurePrimaryHttpMessageHandler(() => _calls);
            });
    }

    private static async Task<Guid> SeedPendingAsync(WarpTestServer server, int attemptCount, bool trackEndpointHealth)
    {
        var deliveryId = Guid.NewGuid();
        var ctx = server.CreateContext();
        ctx.Set<WebhookDelivery>().Add(new WebhookDelivery
        {
            Id = deliveryId,
            EventType = "order.created",
            EventId = Guid.NewGuid().ToString(),
            Url = "https://example.test/hook",
            PayloadJson = "{}",
            SigningMode = WebhookSigning.None,
            RetrySchedule = [TimeSpan.FromMinutes(1)],
            GroupName = Group,
            TrackEndpointHealth = trackEndpointHealth,
            Status = WebhookDeliveryStatus.Pending,
            AttemptCount = attemptCount,
            NextAttemptAt = DateTime.UtcNow.AddMinutes(-5),
            CreatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync(Ct);

        return deliveryId;
    }

    // The executor job that recovery or the stuck-delivery sweep would run for the delivery.
    private static async Task<Guid> RunExecutorAsync(WarpTestServer server, Guid deliveryId)
    {
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new ExecuteWebhookDelivery { DeliveryId = deliveryId }, "default");
        await publisher.SaveChangesAsync(Ct);

        return jobId;
    }

    private static async Task<WebhookDelivery> GetDeliveryAsync(WarpTestServer server, Guid id)
    {
        return await server.CreateContext().Set<WebhookDelivery>()
            .AsNoTracking()
            .Where(x => x.Id == id)
            .FirstAsync(Ct);
    }
}

/// <summary>Stub primary handler for the <c>warp-webhooks</c> client that answers 200 and counts the sends.</summary>
internal sealed class CountingWebhookHandler : HttpMessageHandler
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _count);

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\"ok\"") });
    }
}
