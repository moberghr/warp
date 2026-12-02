namespace Warp.Core.Data.Entities;

/// <summary>
/// The inbox: one message received from outside Warp (an SQS queue, later other brokers), written in the same
/// transaction as the job it created. A second delivery of the same message computes the same <see cref="Id"/>
/// and is dropped as a duplicate. Written by a bridge, never on the worker path; old rows are removed by
/// <c>ExpirationCleanup</c> after <c>ReceivedMessageRetention</c>.
/// </summary>
public class ReceivedMessage
{
    /// <summary>The de-duplication id the receiver derives from the source and the message (deterministic).</summary>
    public Guid Id { get; set; }

    /// <summary>Where the message came from, e.g. the SQS queue URL. Identity only, never payload (§1.2).</summary>
    public required string Source { get; set; }

    /// <summary>When the receiver committed it (UTC).</summary>
    public required DateTime ReceivedAt { get; set; }
}
