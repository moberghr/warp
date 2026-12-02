namespace Warp.Bridge.Sqs;

/// <summary>
/// Job metadata keys the bridge writes: where a received job came from and where a send job went. Identity only,
/// never payloads (§1.2). Addon-prefixed so they cannot collide with other metadata.
/// </summary>
public static class SqsMetadataKeys
{
    /// <summary>On a send job: the queue URL it was sent to.</summary>
    public const string TargetQueueUrl = "SqsTargetQueueUrl";

    /// <summary>On a send job: the SQS <c>MessageId</c> SQS returned.</summary>
    public const string SentMessageId = "SqsSentMessageId";

    /// <summary>On a received job: the queue URL it was received from.</summary>
    public const string SourceQueueUrl = "SqsSourceQueueUrl";

    /// <summary>On a received job: the SQS <c>MessageId</c>.</summary>
    public const string MessageId = "SqsMessageId";

    /// <summary>On a received job that came through SNS: the SNS <c>MessageId</c>.</summary>
    public const string SnsMessageId = "SqsSnsMessageId";

    /// <summary>On a received job that came through SNS: the topic ARN.</summary>
    public const string SnsTopicArn = "SqsSnsTopicArn";

    /// <summary>On a received job: the sender's <c>warp-message-id</c> (its send job's id), when present.</summary>
    public const string SenderWarpMessageId = "SqsSenderWarpMessageId";

    /// <summary>On a received job: when SQS accepted the message (UTC, ISO 8601).</summary>
    public const string SentTimestamp = "SqsSentTimestamp";

    /// <summary>On a received job: SQS's <c>ApproximateReceiveCount</c> for the delivery that created it.</summary>
    public const string ReceiveCount = "SqsReceiveCount";
}
