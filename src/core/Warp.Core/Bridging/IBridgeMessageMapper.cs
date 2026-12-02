namespace Warp.Core.Bridging;

/// <summary>Turns a received message into a job. Built with <see cref="BridgeMappers"/> or a broker package's mappers.</summary>
public interface IBridgeMessageMapper
{
    /// <summary>Maps <paramref name="message"/>; must not throw for a malformed message.</summary>
    BridgeMapResult Map(BridgeInboundMessage message);
}
