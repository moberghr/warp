namespace Warp.Bridge.Sqs;

/// <summary>
/// One received SQS message, recorded in the same transaction as the job it created. A second
/// delivery of the same message computes the same <see cref="Id"/> and is dropped as a duplicate.
/// </summary>
public sealed class SqsInboxEntry
{
    /// <summary>UUIDv5 of the listener's queue URL and the message's de-duplication key.</summary>
    public Guid Id { get; set; }

    /// <summary>When the listener committed the message (UTC).</summary>
    public DateTime ReceivedAt { get; set; }
}
