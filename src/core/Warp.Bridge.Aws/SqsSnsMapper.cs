using System.Text.Json;
using Warp.Core.Bridging;

namespace Warp.Bridge.Aws;

/// <summary>
/// Unwraps the SNS notification envelope (a subscription without raw delivery): the inner mapper sees
/// <c>Message</c> as the body, the envelope's <c>MessageAttributes</c> merged over the SQS ones, and the SNS
/// <c>MessageId</c> as the de-duplication key when the sender set no <c>warp-message-id</c>; the topic is recorded as the message's <see cref="BridgeVia"/>.
/// </summary>
public sealed class SqsSnsMapper : IBridgeMessageMapper
{
    private readonly IBridgeMessageMapper _inner;

    internal SqsSnsMapper(IBridgeMessageMapper inner)
    {
        _inner = inner;
    }

    /// <inheritdoc />
    public IReadOnlyList<Type> JobTypes => _inner.JobTypes;

    /// <inheritdoc />
    public BridgeMapResult Map(BridgeInboundMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(message.Body);
        }
        catch (JsonException)
        {
            return BridgeMapResult.Unmapped("body is not an SNS envelope (not JSON)");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("Type", out var type)
                || type.ValueKind != JsonValueKind.String
                || !string.Equals(type.GetString(), "Notification", StringComparison.Ordinal)
                || !root.TryGetProperty("Message", out var inner)
                || inner.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("MessageId", out var messageId)
                || messageId.ValueKind != JsonValueKind.String)
            {
                return BridgeMapResult.Unmapped("body is not an SNS notification envelope");
            }

            var attributes = new Dictionary<string, string>(message.Attributes, StringComparer.Ordinal);
            if (root.TryGetProperty("MessageAttributes", out var envelopeAttributes) && envelopeAttributes.ValueKind == JsonValueKind.Object)
            {
                foreach (var attribute in envelopeAttributes.EnumerateObject())
                {
                    if (attribute.Value.ValueKind == JsonValueKind.Object
                        && attribute.Value.TryGetProperty("Value", out var value)
                        && value.ValueKind == JsonValueKind.String)
                    {
                        attributes[attribute.Name] = value.GetString()!;
                    }
                }
            }

            var topicArn = root.TryGetProperty("TopicArn", out var topic) && topic.ValueKind == JsonValueKind.String ? topic.GetString()! : string.Empty;
            var snsMessageId = messageId.GetString()!;

            return _inner.Map(new BridgeInboundMessage(message.MessageId, inner.GetString()!, attributes, snsMessageId, new BridgeVia("sns", topicArn, snsMessageId)));
        }
    }
}
