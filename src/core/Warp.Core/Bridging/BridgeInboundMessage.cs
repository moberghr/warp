namespace Warp.Core.Bridging;

/// <summary>A received message as a mapper sees it. An envelope mapper returns a new one with the payload unwrapped.</summary>
public sealed class BridgeInboundMessage
{
    /// <summary>Initializes a new instance of the <see cref="BridgeInboundMessage"/> class.</summary>
    public BridgeInboundMessage(string messageId, string body, IReadOnlyDictionary<string, string> attributes, string? deduplicationKey = null, BridgeVia? via = null)
    {
        MessageId = messageId;
        Body = body;
        Attributes = attributes;
        DeduplicationKey = deduplicationKey;
        Via = via;
    }

    /// <summary>The broker's message id.</summary>
    public string MessageId { get; }

    /// <summary>The body, or the unwrapped payload after an envelope mapper.</summary>
    public string Body { get; }

    /// <summary>String attributes (an envelope's attributes merged in by its mapper).</summary>
    public IReadOnlyDictionary<string, string> Attributes { get; }

    /// <summary>
    /// A key an envelope mapper found (the SNS <c>MessageId</c>). The inbox id is computed from the sender's
    /// <c>warp-message-id</c> when the message carries one, else from this key, else from the broker message id.
    /// </summary>
    public string? DeduplicationKey { get; }

    /// <summary>The envelope the message came through (an SNS topic), set by its mapper.</summary>
    public BridgeVia? Via { get; }
}

/// <summary>An envelope a received message came through.</summary>
/// <param name="Kind">e.g. <c>sns</c>.</param>
/// <param name="Address">e.g. the topic ARN.</param>
/// <param name="MessageId">The envelope's message id.</param>
public sealed record BridgeVia(string Kind, string Address, string MessageId);
