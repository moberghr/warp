using System.Text.Json;
using Warp.Core.Handlers;

namespace Warp.Core.Bridging;

/// <summary>The broker-neutral mappers.</summary>
public static class BridgeMappers
{
    /// <summary>The type comes from the attribute <paramref name="attributeName"/>; the body is JSON (web defaults:
    /// camelCase, case-insensitive, unless <paramref name="jsonOptions"/> says otherwise).</summary>
    public static BridgeTypeAttributeMapper TypeAttribute(string attributeName = BridgeAttributeNames.DefaultType, JsonSerializerOptions? jsonOptions = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attributeName);

        return new BridgeTypeAttributeMapper(attributeName, jsonOptions);
    }

    /// <summary>
    /// Every message is a <typeparamref name="T"/>: for a queue that carries one kind of message. No attribute is read;
    /// the body is JSON (web defaults unless <paramref name="jsonOptions"/> says otherwise).
    /// </summary>
    public static BridgeSingleTypeMapper<T> OneType<T>(JsonSerializerOptions? jsonOptions = null)
        where T : class, IJob =>
        new(jsonOptions);
}
