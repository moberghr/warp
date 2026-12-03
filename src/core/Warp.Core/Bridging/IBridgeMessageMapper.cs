namespace Warp.Core.Bridging;

/// <summary>Turns a received message into a job. Built with <see cref="BridgeMappers"/> or a broker package's mappers.</summary>
public interface IBridgeMessageMapper
{
    /// <summary>Maps <paramref name="message"/>; must not throw for a malformed message.</summary>
    BridgeMapResult Map(BridgeInboundMessage message);

    /// <summary>
    /// The job types this mapper produces, for the dashboard's topology (an edge from the listener's queue to each).
    /// Optional: the default is none, and the listener then draws no receive edges. An envelope mapper forwards its
    /// inner mapper's.
    /// </summary>
    IReadOnlyList<Type> JobTypes => [];
}
