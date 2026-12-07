namespace Warp.Core.Data.Entities;

/// <summary>
/// One message a bridge sent, for the queue page's sent list: the outbound counterpart of <see cref="ReceivedMessage"/>'s
/// list columns. Written in batches by the bridge's send-stats flusher, off the job (best effort: a process that crashes
/// loses its last few seconds of rows, never a send). Only successful sends: a failed attempt is the job's failure.
/// Identity and timing only, never payload (§1.2). Removed by <c>ExpirationCleanup</c> after <c>SentMessageRetention</c>.
/// </summary>
public class SentMessage
{
    public Guid Id { get; set; }

    /// <summary>The target queue's short id (<c>BridgeQueueKeys.QueueId</c> of kind and address, the Bridges page's id).</summary>
    public required string QueueId { get; set; }

    /// <summary>When the broker accepted the message (UTC, the send's end).</summary>
    public required DateTime SentAt { get; set; }

    /// <summary>The send job.</summary>
    public Guid JobId { get; set; }

    /// <summary>The broker's id of the sent message, when it returned one.</summary>
    public string? MessageId { get; set; }

    /// <summary>The type attribute's value the send wrote (the wire name).</summary>
    public string? TypeName { get; set; }

    /// <summary>How long the send took, rounded to whole milliseconds.</summary>
    public int? DurationMs { get; set; }
}
