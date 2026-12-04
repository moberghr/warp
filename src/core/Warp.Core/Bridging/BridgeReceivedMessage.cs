namespace Warp.Core.Bridging;

/// <summary>A message as a broker received it.</summary>
public sealed class BridgeReceivedMessage
{
    /// <summary>The broker's message id.</summary>
    public required string MessageId { get; init; }

    /// <summary>The body as received.</summary>
    public required string Body { get; init; }

    /// <summary>String attributes (message attributes, application properties).</summary>
    public IReadOnlyDictionary<string, string> Attributes { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>What <see cref="IBridgeBroker.AcknowledgeAsync"/> needs to remove it (an SQS receipt handle).</summary>
    public required string AcknowledgeToken { get; init; }

    /// <summary>When the broker accepted the message (UTC), if it says.</summary>
    public DateTime? SentAt { get; init; }

    /// <summary>The delivery attempt this receive is (1 = first), if the broker counts.</summary>
    public int? DeliveryAttempt { get; init; }

    /// <summary>W3C trace context of the sender; the broker converts its own trace header (X-Ray) to it.</summary>
    public string? TraceParent { get; init; }
}
