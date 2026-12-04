using Warp.Core.Bridging;

namespace Warp.Bridge.Aws;

/// <summary>AWS envelope mappers. The broker-neutral ones are in <see cref="BridgeMappers"/>.</summary>
public static class SqsMappers
{
    /// <summary>Unwraps the SNS envelope, then applies <paramref name="inner"/>.</summary>
    public static SqsSnsMapper Sns(IBridgeMessageMapper inner)
    {
        ArgumentNullException.ThrowIfNull(inner);

        return new SqsSnsMapper(inner);
    }
}
