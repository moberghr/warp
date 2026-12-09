using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Warp.Core.Bridging;

namespace Warp.Bridge.Aws;

// Warp's broker seam over SNS, send only: a topic is published to, never received from. A Warp listener receives
// from an SQS queue subscribed to the topic (kind "sqs", SqsMappers.Sns for an enveloped subscription).
internal sealed class SnsBridgeBroker : IBridgeBroker
{
    public const string Kind = "sns";

    private readonly IAmazonSimpleNotificationService _sns;

    public SnsBridgeBroker(IAmazonSimpleNotificationService sns)
    {
        _sns = sns;
    }

    public bool CanReceive => false;

    // arn:aws:sns:region:account:name — the topic name is the last segment.
    public BridgeEndpoint Describe(string address) =>
        new(Kind, address, address[(address.LastIndexOf(':') + 1)..]);

    public Task<IReadOnlyList<BridgeReceivedMessage>> ReceiveAsync(string address, int maxMessages, CancellationToken ct) =>
        throw NotReceivable(address);

    public Task<IReadOnlyList<BridgeAcknowledgeFailure>> AcknowledgeAsync(string address, IReadOnlyList<BridgeReceivedMessage> messages, CancellationToken ct) =>
        throw NotReceivable(address);

    // The same message as an SQS send: the body is the job JSON, the attributes go as String message attributes. SNS
    // hands them on to a subscribed queue: in the envelope's MessageAttributes without raw delivery, as SQS message
    // attributes with it. Over 256 KB (body and attributes) SNS refuses the publish, which fails the job.
    public async Task<BridgeSendResult> SendAsync(string address, BridgeOutgoingMessage message, CancellationToken ct)
    {
        var response = await _sns.PublishAsync(
            new PublishRequest
            {
                TopicArn = address,
                Message = message.Body,
                MessageAttributes = message.Attributes.ToDictionary(
                    x => x.Key,
                    x => new MessageAttributeValue { DataType = "String", StringValue = x.Value },
                    StringComparer.Ordinal),
            },
            ct);

        return new BridgeSendResult(response.MessageId);
    }

    internal static bool IsTopicArn(string address) =>
        address.StartsWith("arn:", StringComparison.Ordinal)
        && address.Split(':') is { Length: 6 } parts
        && string.Equals(parts[2], "sns", StringComparison.Ordinal);

    private static NotSupportedException NotReceivable(string address) =>
        new($"SNS topic {address} cannot be received from: subscribe an SQS queue to it and listen on the queue (AddSqsListener).");
}
