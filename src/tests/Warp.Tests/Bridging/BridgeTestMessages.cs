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

// SendAll markers: the host's own interfaces. Every job type implementing one is sent by AddBridgeSendAll<TMarker>.
public interface IBridgeTestEvent;

public interface IBridgeAuditEvent;

public interface IBridgeUnusedMarker;

public interface IBridgeGenericMarker;

public sealed class BridgeOrderEvent : IJob, IBridgeTestEvent
{
    public string OrderId { get; set; } = string.Empty;
}

public sealed class BridgeRefundEvent : IJob, IBridgeTestEvent, IBridgeAuditEvent
{
    public string OrderId { get; set; } = string.Empty;
}

public sealed class BridgeGenericEvent<T> : IJob, IBridgeGenericMarker
{
    public T? Item { get; set; }
}
