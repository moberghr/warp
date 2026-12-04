namespace Warp.Core.Bridging;

/// <summary>Attribute names Warp writes on a sent message and reads on a received one.</summary>
public static class BridgeAttributeNames
{
    /// <summary>The sending Warp job's id; a receiving Warp de-duplicates on it.</summary>
    public const string WarpMessageId = "warp-message-id";

    /// <summary>W3C trace context of the send.</summary>
    public const string TraceParent = "traceparent";

    /// <summary>
    /// The sending job's host metadata (not Warp's own keys), as one JSON object; a receiving Warp restores each entry
    /// as a metadata key of the job it creates. One attribute, so a broker's attribute cap (ten on SQS) is not spent.
    /// </summary>
    public const string WarpMetadata = "warp-metadata";

    /// <summary>The default name of the type attribute.</summary>
    public const string DefaultType = "Type";
}
