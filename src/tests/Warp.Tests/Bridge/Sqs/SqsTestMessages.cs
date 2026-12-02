using Warp.Core.Handlers;

namespace Warp.Tests.Bridge.Sqs;

// Received from SQS by the listener tests. No handler: the tests assert on the job row.
public sealed class SqsPurchaseEvent : IJob
{
    public string OrderId { get; set; } = string.Empty;

    public decimal Amount { get; set; }
}

// Sent to SQS by the outbound test; the bridge is its only handler.
public sealed class SqsOutboundCommand : IJob
{
    public string OrderId { get; set; } = string.Empty;
}
