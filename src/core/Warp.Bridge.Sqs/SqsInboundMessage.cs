namespace Warp.Bridge.Sqs;

/// <summary>A received message as a mapper sees it. A mapper that unwraps an envelope returns a new one.</summary>
public sealed class SqsInboundMessage
{
    /// <summary>Initializes a new instance of the <see cref="SqsInboundMessage"/> class.</summary>
    public SqsInboundMessage(
        string messageId,
        string body,
        IReadOnlyDictionary<string, string> attributes,
        string? deduplicationKey = null,
        string? snsMessageId = null,
        string? snsTopicArn = null)
    {
        MessageId = messageId;
        Body = body;
        Attributes = attributes;
        DeduplicationKey = deduplicationKey;
        SnsMessageId = snsMessageId;
        SnsTopicArn = snsTopicArn;
    }

    /// <summary>The SQS message id.</summary>
    public string MessageId { get; }

    /// <summary>The body, or the unwrapped payload after an envelope mapper.</summary>
    public string Body { get; }

    /// <summary>String message attributes (envelope attributes merged in by an envelope mapper).</summary>
    public IReadOnlyDictionary<string, string> Attributes { get; }

    /// <summary>
    /// A key an envelope mapper found (the SNS <c>MessageId</c>), which wins over the sender's
    /// <c>warp-message-id</c> and the SQS message id when the inbox id is computed.
    /// </summary>
    public string? DeduplicationKey { get; }

    /// <summary>The SNS <c>MessageId</c>, when the message came through an SNS envelope.</summary>
    public string? SnsMessageId { get; }

    /// <summary>The SNS topic ARN, when the message came through an SNS envelope.</summary>
    public string? SnsTopicArn { get; }
}
