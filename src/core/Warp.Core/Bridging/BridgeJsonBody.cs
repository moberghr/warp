using System.Text.Json;
using Warp.Core.Handlers;

namespace Warp.Core.Bridging;

// The JSON body of a mapped message, shared by the built-in mappers: web defaults (camelCase, case-insensitive) unless
// the caller passes options, and a failure that never quotes the body (§1.2).
internal static class BridgeJsonBody
{
    public static readonly JsonSerializerOptions DefaultOptions = new(JsonSerializerDefaults.Web);

    public static BridgeMapResult Map<T>(BridgeInboundMessage message, string typeName, JsonSerializerOptions options)
        where T : class, IJob
    {
        T? payload;
        try
        {
            payload = JsonSerializer.Deserialize<T>(message.Body, options);
        }
        catch (JsonException ex)
        {
            // The exception's message can quote the body; only its position is safe to keep (§1.2).
            return BridgeMapResult.Unmapped($"body is not a valid {typeof(T).Name} (line {ex.LineNumber}, position {ex.BytePositionInLine})");
        }

        return payload is null
            ? BridgeMapResult.Unmapped("body is null")
            : BridgeMapResult.Mapped(message, typeName, (publisher, parameters) => publisher.Enqueue(payload, parameters));
    }
}
