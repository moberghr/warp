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
    private readonly TrackedStatusRecorder _trackedStatus = new();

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

    // An application that must not miss a dead delivery polls Status = Exhausted with LastAttemptSince. The give-up time
    // is stamped as an ordinary exhaustion stamps its attempt, so the poll finds a delivery whose earlier attempts
    // recorded nothing (null) or recorded long before the poll window.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_PastTheResend_FoundByTheExhaustedPoll(bool lastAttemptLongAgo)
    {
        await using var server = await StartServerAsync();
        var lastAttemptAt = lastAttemptLongAgo ? DateTime.UtcNow.AddDays(-2) : (DateTime?)null;
        var deliveryId = await SeedPendingAsync(server, attemptCount: 3, trackEndpointHealth: false, lastAttemptAt);
        var pollFrom = DateTime.UtcNow.AddMinutes(-1);

        var jobId = await RunExecutorAsync(server, deliveryId);

        await server.WaitForJobState(jobId, State.Completed);
        using var scope = server.GetService<IServiceScopeFactory>().CreateScope();
        var dead = await scope.ServiceProvider.GetRequiredService<IWebhookQueryService>().GetDeliveries(
            new WebhookDeliveryFilter { Status = WebhookDeliveryStatus.Exhausted, LastAttemptSince = pollFrom },
            Ct);
        dead.Items.Select(x => x.Id).ShouldContain(deliveryId);
    }

    // As on an ordinary exhaustion, a handler reading the delivery through the job scope's context sees it Exhausted.
    [TimedFact]
    public async Task Execute_PastTheResend_HandlerReadingThroughTheScopedContextSeesExhausted()
    {
        await using var server = await StartServerAsync();
        var deliveryId = await SeedPendingAsync(server, attemptCount: 3, trackEndpointHealth: false);

        var jobId = await RunExecutorAsync(server, deliveryId);

        await server.WaitForJobState(jobId, State.Completed);
        _trackedStatus.StatusFor(deliveryId).ShouldBe(WebhookDeliveryStatus.Exhausted);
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

    // The last recorded attempt's status code and failure reason are what the dashboard shows for the dead delivery.
    // Ending it without a send records no attempt, so they stay as that attempt wrote them.
    [TimedFact]
    public async Task Execute_PastTheResend_KeepsTheLastAttemptsStatusCodeAndFailureReason()
    {
        await using var server = await StartServerAsync();
        var deliveryId = await SeedPendingAsync(server, attemptCount: 3, trackEndpointHealth: false);
        await server.CreateContext().Set<WebhookDelivery>()
            .Where(x => x.Id == deliveryId)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(x => x.LastStatusCode, 503)
                    .SetProperty(x => x.LastFailureReason, WebhookFailureReason.Timeout),
                Ct);

        var jobId = await RunExecutorAsync(server, deliveryId);

        await server.WaitForJobState(jobId, State.Completed);
        var delivery = await GetDeliveryAsync(server, deliveryId);
        delivery.Status.ShouldBe(WebhookDeliveryStatus.Exhausted);
        delivery.LastStatusCode.ShouldBe(503);
        delivery.LastFailureReason.ShouldBe(WebhookFailureReason.Timeout);
    }

    // A callback that redelivers moves the row past the exhaustion this run settled: its attempt count is reset and its
    // expiry moved forward. The clear after the callback matches only that exhaustion, so the flag Redeliver carried over stays for
    // the redelivered run. The redelivered executor waits on a queue this server does not drain.
    [TimedFact]
    public async Task Execute_PastTheResendWithACallbackThatRedelivers_LeavesTheCarriedFlagSet()
    {
        await using var server = await StartServerAsync(services => services.AddScoped<IWebhookDeliveryExhaustedHandler, RedeliveringExhaustedHandler>());
        var deliveryId = await SeedPendingAsync(server, attemptCount: 3, trackEndpointHealth: false);
        await server.CreateContext().Set<WebhookDelivery>()
            .Where(x => x.Id == deliveryId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Queue, "held"), Ct);

        var jobId = await RunExecutorAsync(server, deliveryId);

        await server.WaitForJobState(jobId, State.Completed);
        var delivery = await GetDeliveryAsync(server, deliveryId);
        delivery.Status.ShouldBe(WebhookDeliveryStatus.Pending);
        delivery.AttemptCount.ShouldBe(0);
        delivery.ExhaustedCallbackPending.ShouldBeTrue();
    }

    private Task<WarpTestServer> StartServerAsync(Action<IServiceCollection>? extra = null)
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
                services.AddSingleton(_trackedStatus);
                services.AddScoped<IWebhookDeliveryExhaustedHandler, TrackedStatusReadingHandler>();
                services.AddSingleton<IWarpNotifier>(sp => new RecordingNotifier(sp.GetRequiredService<NotifierEventRecorder>()));
                services.AddHttpClient("warp-webhooks")
                    .ConfigurePrimaryHttpMessageHandler(() => _calls);
                extra?.Invoke(services);
            });
    }

    private static async Task<Guid> SeedPendingAsync(WarpTestServer server, int attemptCount, bool trackEndpointHealth, DateTime? lastAttemptAt = null)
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
            LastAttemptAt = lastAttemptAt,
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

/// <summary>Records the status a handler reads for a delivery through the job scope's context.</summary>
internal sealed class TrackedStatusRecorder
{
    private readonly Dictionary<Guid, WebhookDeliveryStatus> _statuses = [];
    private readonly Lock _gate = new();

    public void Record(Guid deliveryId, WebhookDeliveryStatus status)
    {
        lock (_gate)
        {
            _statuses[deliveryId] = status;
        }
    }

    public WebhookDeliveryStatus? StatusFor(Guid deliveryId)
    {
        lock (_gate)
        {
            return _statuses.TryGetValue(deliveryId, out var status) ? status : null;
        }
    }
}

/// <summary>Exhausted handler that reads the delivery with FindAsync on the scoped context, as an application might.</summary>
internal sealed class TrackedStatusReadingHandler : IWebhookDeliveryExhaustedHandler
{
    private readonly TestContext _context;
    private readonly TrackedStatusRecorder _recorder;

    public TrackedStatusReadingHandler(TestContext context, TrackedStatusRecorder recorder)
    {
        _context = context;
        _recorder = recorder;
    }

    public async Task OnDeliveryExhaustedAsync(WebhookDeliveryExhausted delivery, CancellationToken cancellationToken)
    {
        var row = await _context.Set<WebhookDelivery>().FindAsync([delivery.DeliveryId], cancellationToken);
        if (row is not null)
        {
            _recorder.Record(delivery.DeliveryId, row.Status);
        }
    }
}

/// <summary>Exhausted handler that redelivers the delivery it is told about, as an application retrying a dead delivery would.</summary>
internal sealed class RedeliveringExhaustedHandler : IWebhookDeliveryExhaustedHandler
{
    private readonly IWebhookCommandService _commands;

    public RedeliveringExhaustedHandler(IWebhookCommandService commands) => _commands = commands;

    public async Task OnDeliveryExhaustedAsync(WebhookDeliveryExhausted delivery, CancellationToken cancellationToken)
    {
        var result = await _commands.Redeliver(delivery.DeliveryId, cancellationToken);
        if (result != WebhookRedeliveryResult.Enqueued)
        {
            throw new InvalidOperationException($"Redeliver returned {result}.");
        }
    }
}
