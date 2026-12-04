namespace Warp.Core.Models;

/// <summary>
/// Where a received job came from, read from the bridge's job metadata (<c>WarpSource*</c>, #441). Broker-neutral:
/// <see cref="Kind"/> is the broker's own string (<c>sqs</c>), never interpreted by Warp.
/// </summary>
public sealed class JobBridgeSourceModel
{
    public string Kind { get; set; } = string.Empty;

    public string Address { get; set; } = string.Empty;

    public string? MessageId { get; set; }

    /// <summary>When the broker accepted the message.</summary>
    public DateTime? SentAt { get; set; }

    /// <summary>Time the message waited at the broker: <see cref="SentAt"/> to the job's creation. Null without <see cref="SentAt"/>.</summary>
    public double? WaitMs { get; set; }

    /// <summary>The broker's delivery attempt that created the job.</summary>
    public int? Attempt { get; set; }

    /// <summary>The sender's send-job id, when the sender is Warp (shown as text when that job is not in this database).</summary>
    public Guid? SenderJobId { get; set; }

    /// <summary>The sender's send job, when it is in this database.</summary>
    public ContinuationInfo? SenderJob { get; set; }

    /// <summary>The envelope the message came through (an SNS topic), when any.</summary>
    public string? ViaKind { get; set; }

    public string? ViaAddress { get; set; }

    public string? ViaMessageId { get; set; }
}

/// <summary>Where a send job sent its message, read from the bridge's job metadata (<c>WarpTarget*</c>, #441).</summary>
public sealed class JobBridgeTargetModel
{
    public string Kind { get; set; } = string.Empty;

    public string Address { get; set; } = string.Empty;

    /// <summary>The broker's id for the sent message; null until the send succeeded.</summary>
    public string? MessageId { get; set; }
}
