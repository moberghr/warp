namespace Warp.Core.Bridging;

/// <summary>A queue's depth as the broker reports it (approximate for most brokers). A value the broker cannot give is null.</summary>
/// <param name="Messages">Messages waiting to be received.</param>
/// <param name="InFlight">Messages received but not yet acknowledged (invisible), when the broker reports it.</param>
/// <param name="OldestMessageAge">Age of the oldest waiting message, when the broker reports it.</param>
public sealed record BridgeQueueDepth(long Messages, long? InFlight, TimeSpan? OldestMessageAge);
