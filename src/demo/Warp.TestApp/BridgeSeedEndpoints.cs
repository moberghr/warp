using System.Text.Json;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.EntityFrameworkCore;
using Warp.Core;
using Warp.Core.Bridging;
using Warp.Core.Entities;
using Warp.Test.Shared;
using Warp.Test.Shared.Bridge;
using SnsAttribute = Amazon.SimpleNotificationService.Model.MessageAttributeValue;
using SqsAttribute = Amazon.SQS.Model.MessageAttributeValue;

namespace Warp.TestApp;

// Seed endpoints for the SQS bridge demo, like the /seed/* ones in Program.cs. Each payload carries a fresh
// Reference so GET /seed/bridge/jobs can find the job a message turned into (the live Playwright spec uses it).
internal static class BridgeSeedEndpoints
{
    // A type name no listener maps: the message stays at the broker (redrive) and becomes a "bridge" issue.
    private const string UnmappableType = "StockRecount";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapBridgeSeeds(this WebApplication app, DemoBridgeEndpoints bridge)
    {
        // Warp → SQS → Warp: N OrderShippedEvent jobs, each sent to warp-orders by the bridge, then received back
        // by warp-worker's sqs:orders listener as a ShipmentNotice.
        app.MapPost("/seed/bridge/send", async (IPublisher publisher, int? count, CancellationToken ct) =>
        {
            var reference = NewReference();
            var jobIds = new List<Guid>();
            for (var i = 0; i < Math.Clamp(count ?? 1, 1, 100); i++)
            {
                jobIds.Add(await publisher.Enqueue(new OrderShippedEvent { OrderId = $"ORD-{reference[..8]}-{i}", Reference = reference }));
            }

            await publisher.SaveChangesAsync(ct);

            return Results.Ok(new { reference, jobIds });
        });

        // A message no Warp produced, straight onto warp-partner with the AWS SDK.
        app.MapPost("/seed/bridge/foreign", async (IAmazonSQS sqs, int? count, CancellationToken ct) =>
        {
            var reference = NewReference();
            var messageIds = new List<string>();
            for (var i = 0; i < Math.Clamp(count ?? 1, 1, 10); i++)
            {
                var body = new PartnerStockChanged { Sku = "SKU-MUG", Quantity = 10 + i, Reference = reference };
                messageIds.Add(await SendAsync(sqs, bridge.PartnerQueueUrl, DemoBridge.StockChangedType, body, ct));
            }

            return Results.Ok(new { reference, messageIds });
        });

        // A PaymentCaptured event through the SNS topic; warp-payments receives it in SNS's envelope.
        app.MapPost("/seed/bridge/sns", async (IAmazonSimpleNotificationService sns, CancellationToken ct) =>
        {
            var reference = NewReference();
            var request = new PublishRequest
            {
                TopicArn = bridge.PaymentsTopicArn,
                Message = JsonSerializer.Serialize(new PaymentCapturedNotice { PaymentId = $"PAY-{reference[..8]}", Reference = reference }, Json),
                MessageAttributes = new()
                {
                    [DemoBridge.TypeAttribute] = new SnsAttribute { DataType = "String", StringValue = DemoBridge.PaymentCapturedType },
                },
            };
            var published = await sns.PublishAsync(request, ct);

            return Results.Ok(new { reference, messageId = published.MessageId });
        });

        // A message whose type no mapper knows.
        app.MapPost("/seed/bridge/unmappable", async (IAmazonSQS sqs, CancellationToken ct) =>
        {
            var reference = NewReference();
            var body = new PartnerStockChanged { Sku = "SKU-CAP", Quantity = 0, Reference = reference };
            var messageId = await SendAsync(sqs, bridge.PartnerQueueUrl, UnmappableType, body, ct);

            return Results.Ok(new { reference, messageId, typeName = UnmappableType });
        });

        // The same message delivered twice: two SQS messages carrying one warp-message-id, which the inbox keys on.
        app.MapPost("/seed/bridge/duplicate", async (IAmazonSQS sqs, CancellationToken ct) =>
        {
            var reference = NewReference();
            var warpMessageId = Guid.NewGuid().ToString();
            var body = new PartnerStockChanged { Sku = "SKU-TEE", Quantity = 7, Reference = reference };
            var first = await SendAsync(sqs, bridge.PartnerQueueUrl, DemoBridge.StockChangedType, body, ct, warpMessageId);
            var second = await SendAsync(sqs, bridge.PartnerQueueUrl, DemoBridge.StockChangedType, body, ct, warpMessageId);

            return Results.Ok(new { reference, warpMessageId, messageIds = new[] { first, second } });
        });

        // The jobs whose payload carries a reference: the sent job and/or the job a received message became.
        app.MapGet("/seed/bridge/jobs", async (TestContext context, string reference, CancellationToken ct) =>
        {
            var jobs = await context.Set<Job>()
                .AsNoTracking()
                .Where(x => x.Message != null)
                .Where(x => x.Message!.Contains(reference))
                .OrderBy(x => x.CreateTime)
                .Select(x =>
                    new
                    {
                        x.Id,
                        x.Type,
                        State = x.CurrentState.ToString(),
                        x.TraceId,
                    })
                .ToListAsync(ct);

            return Results.Ok(jobs.Select(x =>
                new
                {
                    x.Id,
                    x.Type,
                    x.State,
                    TraceId = x.TraceId?.ToString("N"),
                }));
        });
    }

    private static string NewReference() => Guid.NewGuid().ToString("N");

    private static async Task<string> SendAsync(IAmazonSQS sqs, string queueUrl, string typeName, object body, CancellationToken ct, string? warpMessageId = null)
    {
        var attributes = new Dictionary<string, SqsAttribute>
        {
            [DemoBridge.TypeAttribute] = new() { DataType = "String", StringValue = typeName },
        };
        if (warpMessageId is not null)
        {
            attributes[BridgeAttributeNames.WarpMessageId] = new() { DataType = "String", StringValue = warpMessageId };
        }

        var request = new SendMessageRequest
        {
            QueueUrl = queueUrl,
            MessageBody = JsonSerializer.Serialize(body, Json),
            MessageAttributes = attributes,
        };
        var sent = await sqs.SendMessageAsync(request, ct);

        return sent.MessageId;
    }
}
