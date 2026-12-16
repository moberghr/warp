namespace Warp.Core.Bridging;

/// <summary>
/// Job metadata a bridge writes, broker-neutral: where a received job came from, where a send job went. Identity
/// only, never payloads (§1.2). The dashboard reads these keys for any broker.
/// </summary>
internal static class BridgeMetadataKeys
{
    /// <summary>Received job: broker kind of the source (e.g. <c>sqs</c>).</summary>
    public const string SourceKind = "WarpSourceKind";

    /// <summary>Received job: the source address (queue URL).</summary>
    public const string SourceAddress = "WarpSourceAddress";

    /// <summary>Received job: the broker's message id.</summary>
    public const string SourceMessageId = "WarpSourceMessageId";

    /// <summary>Received job: when the broker accepted the message (UTC, ISO 8601).</summary>
    public const string SourceSentAt = "WarpSourceSentAt";

    /// <summary>Received job: the delivery attempt that created it.</summary>
    public const string SourceAttempt = "WarpSourceAttempt";

    /// <summary>Received job: the sender's send-job id (<c>warp-message-id</c>), when the sender is Warp.</summary>
    public const string SourceSenderJobId = "WarpSourceSenderJobId";

    /// <summary>Received job that came through an envelope (SNS): its kind (e.g. <c>sns</c>).</summary>
    public const string SourceViaKind = "WarpSourceViaKind";

    /// <summary>Received job that came through an envelope: its address (topic ARN).</summary>
    public const string SourceViaAddress = "WarpSourceViaAddress";

    /// <summary>Received job that came through an envelope: its message id.</summary>
    public const string SourceViaMessageId = "WarpSourceViaMessageId";

    /// <summary>Send job: broker kind of the target.</summary>
    public const string TargetKind = "WarpTargetKind";

    /// <summary>Send job: the target address.</summary>
    public const string TargetAddress = "WarpTargetAddress";

    /// <summary>Send job: the broker's id for the sent message.</summary>
    public const string TargetMessageId = "WarpTargetMessageId";

    /// <summary>Prefix of the keys that copy a received message's attributes.</summary>
    public const string AttributePrefix = "attr.";
}
