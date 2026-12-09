namespace Warp.Core.Bridging;

/// <summary>A message Warp sends through a broker: the serialized job and the attributes to carry.</summary>
public sealed class BridgeOutgoingMessage
{
    /// <summary>The body (the job, serialized as JSON).</summary>
    public required string Body { get; init; }

    /// <summary>String attributes: the type attribute, <c>warp-message-id</c>, <c>traceparent</c>.</summary>
    public required IReadOnlyDictionary<string, string> Attributes { get; init; }
}
