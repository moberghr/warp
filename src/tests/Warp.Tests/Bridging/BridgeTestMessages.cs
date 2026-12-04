using Warp.Core.Handlers;

namespace Warp.Tests.Bridging;

// Received through a bridge by the listener tests. No handler: the tests assert on the job row.
public sealed class BridgePurchaseEvent : IJob
{
    public string OrderId { get; set; } = string.Empty;

    public decimal Amount { get; set; }
}

// Sent through a bridge by the send tests; the bridge is its only handler.
public sealed class BridgeOutboundCommand : IJob
{
    public string OrderId { get; set; } = string.Empty;
}

// A generic job type: it has no default wire name, so a send or a mapper must name it.
public sealed class BridgeEnvelope<T> : IJob
{
    public T? Item { get; set; }
}
