using System.Text.Json;

namespace Warp.Bridge.Sqs;

/// <summary>The built-in message mappers.</summary>
public static class SqsMappers
{
    /// <summary>The type comes from the message attribute <paramref name="attributeName"/>; the body is JSON
    /// (web defaults: camelCase, case-insensitive, unless <paramref name="jsonOptions"/> says otherwise).</summary>
    public static SqsTypeAttributeMapper TypeAttribute(string attributeName = SqsAttributeNames.DefaultType, JsonSerializerOptions? jsonOptions = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attributeName);

        return new SqsTypeAttributeMapper(attributeName, jsonOptions);
    }

    /// <summary>Unwraps the SNS envelope, then applies <paramref name="inner"/>.</summary>
    public static SqsSnsMapper Sns(ISqsMessageMapper inner)
    {
        ArgumentNullException.ThrowIfNull(inner);

        return new SqsSnsMapper(inner);
    }
}
