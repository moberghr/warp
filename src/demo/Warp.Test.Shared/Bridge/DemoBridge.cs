using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Warp.Test.Shared.Bridge;

/// <summary>The broker addresses the demo apps register the SQS bridge against.</summary>
public sealed record DemoBridgeEndpoints(string OrdersQueueUrl, string OrderEventsQueueUrl, string SupplierQueueUrl, string OrderEventsTopicArn, string PartnerShipmentsQueueUrl);

// The SQS bridge demo's broker topology, against the Floci emulator the AppHost runs. The bridge never creates
// queues or topics, so the migrator provisions them (ProvisionAsync) and the apps only look them up (ResolveAsync).
//   orders                   the orders app (warp-app) sends OrderPlaced here; fulfilment (warp-worker) listens
//   fulfilment-order-events  fed by the order-events SNS topic (raw delivery OFF, so the SNS envelope is unwrapped)
//   partner-shipments        the orders app sends PartnerShipmentNotice here for a shipping partner; nobody in Warp listens
//   supplier-stock           messages no Warp produced (a supplier system); unmappable ones go to supplier-stock-dlq
//                            after 2 receives
public static class DemoBridge
{
    public const string ServiceUrlKey = "Bridge:ServiceUrl";
    public const string OrdersQueue = "orders";

    /// <summary>A shipping partner's queue: the demo only sends to it (nobody in Warp listens), a send-only queue.</summary>
    public const string PartnerShipmentsQueue = "partner-shipments";
    public const string OrderEventsQueue = "fulfilment-order-events";
    public const string SupplierQueue = "supplier-stock";
    public const string SupplierDeadLetterQueue = "supplier-stock-dlq";
    public const string OrderEventsTopic = "order-events";

    /// <summary>The Warp queue every demo listener feeds; the worker drains it.</summary>
    public const string WarpQueue = "bridge-in";

    // Floci accepts any credentials; these are the emulator's conventional placeholders, not secrets (§1.1).
    private static readonly BasicAWSCredentials EmulatorCredentials = new("test", "test");

    /// <summary>The emulator URL the AppHost injects, or null when the app runs without it (bridge off).</summary>
    public static string? ServiceUrl(IConfiguration configuration) =>
        configuration[ServiceUrlKey] is { Length: > 0 } url ? url : null;

    public static AmazonSQSClient CreateSqsClient(string serviceUrl) =>
        new(EmulatorCredentials, new AmazonSQSConfig { ServiceURL = serviceUrl, AuthenticationRegion = "us-east-1" });

    public static AmazonSimpleNotificationServiceClient CreateSnsClient(string serviceUrl) =>
        new(EmulatorCredentials, new AmazonSimpleNotificationServiceConfig { ServiceURL = serviceUrl, AuthenticationRegion = "us-east-1" });

    /// <summary>Registers the emulator-bound AWS clients; the bridge resolves <see cref="IAmazonSQS"/> from DI.</summary>
    public static void AddDemoAwsClients(this IServiceCollection services, string serviceUrl)
    {
        // The gate is demo-only (DemoIntakeGate): it lets a walkthrough hold back the fulfilment listener's receives.
        services.AddSingleton<DemoIntakeGate>();
        services.AddSingleton<IAmazonSQS>(sp => new DemoGatedSqsClient(
            EmulatorCredentials,
            new AmazonSQSConfig { ServiceURL = serviceUrl, AuthenticationRegion = "us-east-1" },
            sp.GetRequiredService<DemoIntakeGate>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IAmazonSimpleNotificationService>(_ => CreateSnsClient(serviceUrl));
    }

    /// <summary>Creates the queues, the topic and its subscription. Idempotent, so a restart re-runs it safely.</summary>
    public static async Task<DemoBridgeEndpoints> ProvisionAsync(string serviceUrl, CancellationToken ct)
    {
        using var sqs = CreateSqsClient(serviceUrl);
        using var sns = CreateSnsClient(serviceUrl);

        var orders = await sqs.CreateQueueAsync(OrdersQueue, ct);
        var partnerShipments = await sqs.CreateQueueAsync(PartnerShipmentsQueue, ct);
        var orderEvents = await sqs.CreateQueueAsync(OrderEventsQueue, ct);
        var deadLetter = await sqs.CreateQueueAsync(SupplierDeadLetterQueue, ct);
        var deadLetterArn = await QueueArnAsync(sqs, deadLetter.QueueUrl, ct);
        var supplier = await sqs.CreateQueueAsync(
            new CreateQueueRequest
            {
                QueueName = SupplierQueue,
                Attributes = new()
                {
                    ["RedrivePolicy"] = $$"""{"deadLetterTargetArn":"{{deadLetterArn}}","maxReceiveCount":"2"}""",
                },
            },
            ct);

        var topic = await sns.CreateTopicAsync(OrderEventsTopic, ct);
        var orderEventsArn = await QueueArnAsync(sqs, orderEvents.QueueUrl, ct);

        // Raw message delivery stays OFF: the queue receives SNS's JSON envelope, which SqsMappers.Sns unwraps.
        await sns.SubscribeAsync(new SubscribeRequest { TopicArn = topic.TopicArn, Protocol = "sqs", Endpoint = orderEventsArn }, ct);

        return new DemoBridgeEndpoints(orders.QueueUrl, orderEvents.QueueUrl, supplier.QueueUrl, topic.TopicArn, partnerShipments.QueueUrl);
    }

    /// <summary>Looks up what <see cref="ProvisionAsync"/> created; the apps start after the migrator has run it.</summary>
    public static async Task<DemoBridgeEndpoints> ResolveAsync(string serviceUrl, CancellationToken ct)
    {
        using var sqs = CreateSqsClient(serviceUrl);
        using var sns = CreateSnsClient(serviceUrl);

        var orders = await sqs.GetQueueUrlAsync(OrdersQueue, ct);
        var partnerShipments = await sqs.GetQueueUrlAsync(PartnerShipmentsQueue, ct);
        var orderEvents = await sqs.GetQueueUrlAsync(OrderEventsQueue, ct);
        var supplier = await sqs.GetQueueUrlAsync(SupplierQueue, ct);

        // CreateTopic on an existing name returns its ARN without changing it.
        var topic = await sns.CreateTopicAsync(OrderEventsTopic, ct);

        return new DemoBridgeEndpoints(orders.QueueUrl, orderEvents.QueueUrl, supplier.QueueUrl, topic.TopicArn, partnerShipments.QueueUrl);
    }

    private static async Task<string> QueueArnAsync(AmazonSQSClient sqs, string queueUrl, CancellationToken ct)
    {
        var attributes = await sqs.GetQueueAttributesAsync(queueUrl, ["QueueArn"], ct);

        return attributes.Attributes["QueueArn"];
    }
}
