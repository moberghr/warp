using System.Text.Json;
using Warp.Core.Handlers;

namespace Warp.Core.Bridging;

/// <summary>Reads the type from a message attribute and the payload from the body (JSON).</summary>
public sealed class BridgeTypeAttributeMapper : IBridgeMessageMapper
{
    private static readonly JsonSerializerOptions DefaultJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _attributeName;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly Dictionary<string, Func<BridgeInboundMessage, string, BridgeMapResult>> _types = new(StringComparer.Ordinal);
    private readonly List<Type> _jobTypes = [];

    internal BridgeTypeAttributeMapper(string attributeName, JsonSerializerOptions? jsonOptions)
    {
        _attributeName = attributeName;
        _jsonOptions = jsonOptions ?? DefaultJsonOptions;
    }

    // The job types this mapper produces: the topology draws an edge from the listener's queue to each.
    internal IReadOnlyList<Type> JobTypes => _jobTypes;

    /// <summary>Maps messages whose type attribute is <paramref name="typeName"/> to <typeparamref name="T"/>.</summary>
    public BridgeTypeAttributeMapper Map<T>(string typeName)
        where T : class, IJob
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeName);

        if (!_types.TryAdd(typeName, (message, name) => Deserialize<T>(message, name)))
        {
            throw new InvalidOperationException($"Type name '{typeName}' is already mapped.");
        }

        if (!_jobTypes.Contains(typeof(T)))
        {
            _jobTypes.Add(typeof(T));
        }

        return this;
    }

    /// <inheritdoc />
    public BridgeMapResult Map(BridgeInboundMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!message.Attributes.TryGetValue(_attributeName, out var typeName))
        {
            return BridgeMapResult.Unmapped($"no '{_attributeName}' attribute");
        }

        return _types.TryGetValue(typeName, out var map)
            ? map(message, typeName)
            : BridgeMapResult.Unmapped($"unknown type '{typeName}'", typeName);
    }

    private BridgeMapResult Deserialize<T>(BridgeInboundMessage message, string typeName)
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
            return BridgeMapResult.Unmapped($"body is not a valid {typeof(T).Name} (line {ex.LineNumber}, position {ex.BytePositionInLine})");
        }

        return payload is null
            ? BridgeMapResult.Unmapped("body is null")
            : BridgeMapResult.Mapped(message, typeName, (publisher, parameters) => publisher.Enqueue(payload, parameters));
    }
}
