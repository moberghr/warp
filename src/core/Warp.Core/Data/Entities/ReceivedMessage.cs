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

    // What the queue page's "Recent messages" list shows. Identity and timing only, never payload (§1.2).

    /// <summary>
    /// The queue's short id (16 hex, <c>BridgeQueueKeys.QueueId</c> of kind and address, the Bridges page's id):
    /// the leading key of the (QueueId, ReceivedAt) index, since <see cref="Source"/> is too long for an index key.
    /// </summary>
    public string? QueueId { get; set; }

    /// <summary>The job the message became, in the same save.</summary>
    public Guid? JobId { get; set; }

    /// <summary>The broker's id of the message as received (the SQS message id).</summary>
    public string? MessageId { get; set; }

    /// <summary>The type name the mapper matched (the wire name, not a .NET type).</summary>
    public string? TypeName { get; set; }

    /// <summary>When the broker accepted the message (UTC), when it says; ReceivedAt minus this is the wait in the queue.</summary>
    public DateTime? SentAt { get; set; }
}
