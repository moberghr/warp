using System.Text.Json;
using Warp.Core.Handlers;

namespace Warp.Bridge.Sqs;

/// <summary>Reads the type from a message attribute and the payload from the body (JSON).</summary>
public sealed class SqsTypeAttributeMapper : ISqsMessageMapper
{
    private static readonly JsonSerializerOptions DefaultJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _attributeName;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly Dictionary<string, Func<SqsInboundMessage, string, SqsMapResult>> _types = new(StringComparer.Ordinal);

    internal SqsTypeAttributeMapper(string attributeName, JsonSerializerOptions? jsonOptions)
    {
        _attributeName = attributeName;
        _jsonOptions = jsonOptions ?? DefaultJsonOptions;
    }

    /// <summary>Maps messages whose type attribute is <paramref name="typeName"/> to <typeparamref name="T"/>.</summary>
    public SqsTypeAttributeMapper Map<T>(string typeName)
        where T : class, IJob
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeName);

        if (!_types.TryAdd(typeName, (message, name) => Deserialize<T>(message, name)))
        {
            throw new InvalidOperationException($"Type name '{typeName}' is already mapped.");
        }

        return this;
    }

    /// <inheritdoc />
    public SqsMapResult Map(SqsInboundMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!message.Attributes.TryGetValue(_attributeName, out var typeName))
        {
            return SqsMapResult.Unmapped($"no '{_attributeName}' attribute");
        }

        return _types.TryGetValue(typeName, out var map)
            ? map(message, typeName)
            : SqsMapResult.Unmapped($"unknown type '{typeName}'");
    }

    private SqsMapResult Deserialize<T>(SqsInboundMessage message, string typeName)
        where T : class, IJob
    {
        T? payload;
        try
        {
            payload = JsonSerializer.Deserialize<T>(message.Body, _jsonOptions);
        }
        catch (JsonException ex)
        {
            // The exception's message can quote the body; only its position is safe to keep (§1.2).
            return SqsMapResult.Unmapped($"body is not a valid {typeof(T).Name} (line {ex.LineNumber}, position {ex.BytePositionInLine})");
        }

        return payload is null
            ? SqsMapResult.Unmapped("body is null")
            : SqsMapResult.Mapped(message, typeName, (publisher, parameters) => publisher.Enqueue(payload, parameters));
    }
}
