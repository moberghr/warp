using System.Globalization;
using Amazon.SQS;
using Amazon.SQS.Model;
using Warp.Core.Bridging;

namespace Warp.Bridge.Aws;

// Warp's broker seam over the SQS API: everything AWS-shaped (request types, attribute data types, system
// attributes, X-Ray) stays here; Core sees strings.
internal sealed class SqsBridgeBroker : IBridgeBroker
{
    public const string Kind = "sqs";

    private const string AwsTraceHeader = "AWSTraceHeader";
    private const string SentTimestamp = "SentTimestamp";
    private const string ReceiveCount = "ApproximateReceiveCount";
    private const string VisibleMessages = "ApproximateNumberOfMessages";
    private const string InvisibleMessages = "ApproximateNumberOfMessagesNotVisible";

    private readonly IAmazonSQS _sqs;
    private readonly SqsReceiveSettings _settings;

    public SqsBridgeBroker(IAmazonSQS sqs, SqsReceiveSettings settings)
    {
        _sqs = sqs;
        _settings = settings;
    }

    public BridgeEndpoint Describe(string address) =>
        new(Kind, address, address[(address.LastIndexOf('/') + 1)..]);

    public async Task<IReadOnlyList<BridgeReceivedMessage>> ReceiveAsync(string address, int maxMessages, CancellationToken ct)
    {
        var response = await _sqs.ReceiveMessageAsync(
            new ReceiveMessageRequest
            {
                QueueUrl = address,
                MaxNumberOfMessages = Math.Min(maxMessages, 10),
                WaitTimeSeconds = _settings.WaitTimeSeconds(address),
                MessageAttributeNames = ["All"],
                MessageSystemAttributeNames = [AwsTraceHeader, SentTimestamp, ReceiveCount],
            },
            ct);

        // SDK v4 returns null, not an empty list, for an empty receive.
        if (response.Messages is not { Count: > 0 } messages)
        {
            return [];
        }

        return [.. messages.Select(ToBridgeMessage)];
    }

    public async Task<IReadOnlyList<BridgeAcknowledgeFailure>> AcknowledgeAsync(string address, IReadOnlyList<BridgeReceivedMessage> messages, CancellationToken ct)
    {
        var failures = new List<BridgeAcknowledgeFailure>();

        // DeleteMessageBatch takes at most 10 entries; the entry id is the index into the chunk.
        foreach (var chunk in messages.Chunk(10))
        {
            var response = await _sqs.DeleteMessageBatchAsync(
                new DeleteMessageBatchRequest
                {
                    QueueUrl = address,
                    Entries =
                    [
                        .. chunk.Select((x, i) =>
                            new DeleteMessageBatchRequestEntry
                            {
                                Id = i.ToString(CultureInfo.InvariantCulture),
                                ReceiptHandle = x.AcknowledgeToken,
                            }),
                    ],
                },
                ct);

            foreach (var failed in response.Failed ?? [])
            {
                var index = int.Parse(failed.Id, NumberStyles.None, CultureInfo.InvariantCulture);
                failures.Add(new BridgeAcknowledgeFailure(chunk[index].MessageId, failed.Code, failed.Message));
            }
        }

        return failures;
    }

    // Needs sqs:GetQueueAttributes. SQS reports no age for the oldest message through this call (only CloudWatch's
    // ApproximateAgeOfOldestMessage), so that stays null.
    public async Task<BridgeQueueDepth?> GetDepthAsync(string address, CancellationToken ct)
    {
        var response = await _sqs.GetQueueAttributesAsync(
            new GetQueueAttributesRequest
            {
                QueueUrl = address,
                AttributeNames = [VisibleMessages, InvisibleMessages],
            },
            ct);
        var attributes = response.Attributes ?? [];

        return new BridgeQueueDepth(
            Count(attributes, VisibleMessages) ?? 0,
            Count(attributes, InvisibleMessages),
            OldestMessageAge: null);

        static long? Count(Dictionary<string, string> attributes, string name) =>
            attributes.TryGetValue(name, out var value) && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;
    }

    public async Task<BridgeSendResult> SendAsync(string address, BridgeOutgoingMessage message, CancellationToken ct)
    {
        var response = await _sqs.SendMessageAsync(
            new SendMessageRequest
            {
                QueueUrl = address,
                MessageBody = message.Body,
                MessageAttributes = message.Attributes.ToDictionary(
                    x => x.Key,
                    x => new MessageAttributeValue { DataType = "String", StringValue = x.Value },
                    StringComparer.Ordinal),
            },
            ct);

        return new BridgeSendResult(response.MessageId);
    }

    private static BridgeReceivedMessage ToBridgeMessage(Message message)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in message.MessageAttributes ?? [])
        {
            if (value.StringValue is { } stringValue)
            {
                attributes[name] = stringValue;
            }
        }

        var system = message.Attributes ?? [];

        return new BridgeReceivedMessage
        {
            MessageId = message.MessageId,
            Body = message.Body ?? string.Empty,
            Attributes = attributes,
            AcknowledgeToken = message.ReceiptHandle,
            SentAt = system.GetValueOrDefault(SentTimestamp) is { } sent && long.TryParse(sent, NumberStyles.None, CultureInfo.InvariantCulture, out var sentMs)
                ? DateTimeOffset.FromUnixTimeMilliseconds(sentMs).UtcDateTime
                : null,
            DeliveryAttempt = system.GetValueOrDefault(ReceiveCount) is { } count && int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var receiveCount)
                ? receiveCount
                : null,
            TraceParent = attributes.GetValueOrDefault(BridgeAttributeNames.TraceParent)
                ?? SqsTraceContext.AwsTraceHeaderToTraceParent(system.GetValueOrDefault(AwsTraceHeader)),
        };
    }
}
