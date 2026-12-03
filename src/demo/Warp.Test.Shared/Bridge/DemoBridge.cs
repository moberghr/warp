using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Warp.Test.Shared.Bridge;

/// <summary>The broker addresses the demo apps register the SQS bridge against.</summary>
public sealed record DemoBridgeEndpoints(string OrdersQueueUrl, string PaymentsQueueUrl, string PartnerQueueUrl, string PaymentsTopicArn);

// The SQS bridge demo's broker topology, against the Floci emulator the AppHost runs. The bridge never creates
// queues or topics, so the migrator provisions them (ProvisionAsync) and the apps only look them up (ResolveAsync).
//   warp-orders    warp-app sends OrderShippedEvent here; warp-worker listens (Warp → SQS → Warp)
//   warp-payments  fed by the warp-payment-events SNS topic (raw delivery OFF, so the SNS envelope is unwrapped)
//   warp-partner   messages no Warp produced (a partner system); unmappable ones go to warp-partner-dlq after 2 receives
public static class DemoBridge
{
    public const string ServiceUrlKey = "Bridge:ServiceUrl";
    public const string OrdersQueue = "warp-orders";
    public const string PaymentsQueue = "warp-payments";
    public const string PartnerQueue = "warp-partner";
    public const string PartnerDeadLetterQueue = "warp-partner-dlq";
    public const string PaymentsTopic = "warp-payment-events";

    /// <summary>The Warp queue every demo listener feeds; the worker drains it.</summary>
    public const string WarpQueue = "bridge-in";

    public const string TypeAttribute = "Type";
    public const string OrderShippedType = "OrderShipped";
    public const string PaymentCapturedType = "PaymentCaptured";
    public const string StockChangedType = "StockChanged";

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
        services.AddSingleton<IAmazonSQS>(_ => CreateSqsClient(serviceUrl));
        services.AddSingleton<IAmazonSimpleNotificationService>(_ => CreateSnsClient(serviceUrl));
    }

    /// <summary>Creates the queues, the topic and its subscription. Idempotent, so a restart re-runs it safely.</summary>
    public static async Task<DemoBridgeEndpoints> ProvisionAsync(string serviceUrl, CancellationToken ct)
    {
        using var sqs = CreateSqsClient(serviceUrl);
        using var sns = CreateSnsClient(serviceUrl);

        var orders = await sqs.CreateQueueAsync(OrdersQueue, ct);
        var payments = await sqs.CreateQueueAsync(PaymentsQueue, ct);
        var deadLetter = await sqs.CreateQueueAsync(PartnerDeadLetterQueue, ct);
        var deadLetterArn = await QueueArnAsync(sqs, deadLetter.QueueUrl, ct);
        var partner = await sqs.CreateQueueAsync(
            new CreateQueueRequest
            {
                QueueName = PartnerQueue,
                Attributes = new()
                {
                    ["RedrivePolicy"] = $$"""{"deadLetterTargetArn":"{{deadLetterArn}}","maxReceiveCount":"2"}""",
                },
            },
            ct);

        var topic = await sns.CreateTopicAsync(PaymentsTopic, ct);
        var paymentsArn = await QueueArnAsync(sqs, payments.QueueUrl, ct);

        // Raw message delivery stays OFF: the queue receives SNS's JSON envelope, which SqsMappers.Sns unwraps.
        await sns.SubscribeAsync(new SubscribeRequest { TopicArn = topic.TopicArn, Protocol = "sqs", Endpoint = paymentsArn }, ct);

        return new DemoBridgeEndpoints(orders.QueueUrl, payments.QueueUrl, partner.QueueUrl, topic.TopicArn);
    }

    /// <summary>Looks up what <see cref="ProvisionAsync"/> created; the apps start after the migrator has run it.</summary>
    public static async Task<DemoBridgeEndpoints> ResolveAsync(string serviceUrl, CancellationToken ct)
    {
        using var sqs = CreateSqsClient(serviceUrl);
        using var sns = CreateSnsClient(serviceUrl);

        var orders = await sqs.GetQueueUrlAsync(OrdersQueue, ct);
        var payments = await sqs.GetQueueUrlAsync(PaymentsQueue, ct);
        var partner = await sqs.GetQueueUrlAsync(PartnerQueue, ct);

        // CreateTopic on an existing name returns its ARN without changing it.
        var topic = await sns.CreateTopicAsync(PaymentsTopic, ct);

        return new DemoBridgeEndpoints(orders.QueueUrl, payments.QueueUrl, partner.QueueUrl, topic.TopicArn);
    }

    private static async Task<string> QueueArnAsync(AmazonSQSClient sqs, string queueUrl, CancellationToken ct)
    {
        var attributes = await sqs.GetQueueAttributesAsync(queueUrl, ["QueueArn"], ct);

        return attributes.Attributes["QueueArn"];
    }
}
