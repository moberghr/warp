using System.Text.Json;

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
}
