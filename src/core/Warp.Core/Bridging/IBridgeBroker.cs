namespace Warp.Core.Bridging;

/// <summary>
/// The seam between Warp and a message broker it bridges to (SQS today). A broker package implements it and
/// registers it as a keyed service under its <see cref="BridgeEndpoint.Kind"/>; Warp owns everything else:
/// the listener loop, mapping, de-duplication against the inbox, the send job and the source/target facts.
/// Addresses are the broker's own (an SQS queue URL), passed through untouched.
/// </summary>
public interface IBridgeBroker
{
    /// <summary>Names the endpoint at <paramref name="address"/>; no I/O.</summary>
    BridgeEndpoint Describe(string address);

    /// <summary>
    /// Receives up to <paramref name="maxMessages"/> messages, waiting as the broker sees fit (a long poll).
    /// Returns an empty list when nothing arrived. Received messages stay at the broker until acknowledged.
    /// </summary>
    Task<IReadOnlyList<BridgeReceivedMessage>> ReceiveAsync(string address, int maxMessages, CancellationToken ct);

    /// <summary>
    /// Removes <paramref name="messages"/> from the broker. Returns the entries that failed (empty when all
    /// succeeded); a failed entry is redelivered later and dropped by the inbox. Throwing means all failed.
    /// </summary>
    Task<IReadOnlyList<BridgeAcknowledgeFailure>> AcknowledgeAsync(string address, IReadOnlyList<BridgeReceivedMessage> messages, CancellationToken ct);

    /// <summary>Sends one message. Throwing fails the send job, which Warp retries.</summary>
    Task<BridgeSendResult> SendAsync(string address, BridgeOutgoingMessage message, CancellationToken ct);
}
