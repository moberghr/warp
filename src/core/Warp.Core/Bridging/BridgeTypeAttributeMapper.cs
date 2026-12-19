using System.Text.Json;
using Warp.Core.Handlers;

namespace Warp.Core.Bridging;

/// <summary>Reads the type from a message attribute and the payload from the body (JSON).</summary>
public sealed class BridgeTypeAttributeMapper : IBridgeMessageMapper
{
    internal const int MaxUnknownTypeNameLength = 128;

    private readonly string _attributeName;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly Dictionary<string, Func<BridgeInboundMessage, string, BridgeMapResult>> _types = new(StringComparer.Ordinal);
    private readonly List<Type> _jobTypes = [];

    internal BridgeTypeAttributeMapper(string attributeName, JsonSerializerOptions? jsonOptions)
    {
        _attributeName = attributeName;
        _jsonOptions = jsonOptions ?? BridgeJsonBody.DefaultOptions;
    }

    /// <inheritdoc />
    public IReadOnlyList<Type> JobTypes => _jobTypes;

    /// <summary>
    /// Maps messages whose type attribute is <typeparamref name="T"/>'s default wire name
    /// (<see cref="BridgeTypeNames.DefaultFor"/>: its simple name), the name a Warp send of the same class writes.
    /// A generic type has no default: name it with <see cref="Map{T}(string)"/>.
    /// </summary>
    public BridgeTypeAttributeMapper Map<T>()
        where T : class, IJob =>
        Map<T>(BridgeTypeNames.Require(typeof(T), $"Map<{typeof(T).Name}>()"));

    /// <summary>Maps messages whose type attribute is <paramref name="typeName"/> to <typeparamref name="T"/>.</summary>
    public BridgeTypeAttributeMapper Map<T>(string typeName)
        where T : class, IJob
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeName);

        if (!_types.TryAdd(typeName, (message, name) => BridgeJsonBody.Map<T>(message, name, _jsonOptions)))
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

        if (_types.TryGetValue(typeName, out var map))
        {
            return map(message, typeName);
        }

        var shown = Clean(typeName);

        return BridgeMapResult.Unmapped($"unknown type '{shown}'", shown);
    }

    // The sender chooses the attribute's text: it reaches a log line and an issue, so it is cut and kept to one line.
    internal static string Clean(string typeName)
    {
        var cut = typeName.Length > MaxUnknownTypeNameLength ? typeName[..MaxUnknownTypeNameLength] : typeName;
        if (cut.Length < typeName.Length && char.IsHighSurrogate(cut[^1]))
        {
            cut = cut[..^1];
        }

        return string.Concat(cut.Select(x => char.IsControl(x) || x is '\u2028' or '\u2029' ? '?' : x));
    }
}
