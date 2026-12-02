namespace Warp.Bridge.Sqs;

/// <summary>Message attribute names the bridge writes and reads.</summary>
public static class SqsAttributeNames
{
    /// <summary>The sending Warp job's id; a receiving bridge de-duplicates on it.</summary>
    public const string WarpMessageId = "warp-message-id";

    /// <summary>W3C trace context of the send.</summary>
    public const string TraceParent = "traceparent";

    /// <summary>The default name of the type attribute.</summary>
    public const string DefaultType = "Type";

    /// <summary>The X-Ray trace header, a system attribute set by AWS services.</summary>
    public const string AwsTraceHeader = "AWSTraceHeader";

    /// <summary>Prefix of the job metadata keys that copy a received message's attributes.</summary>
    public const string MetadataPrefix = "sqs.";
}
