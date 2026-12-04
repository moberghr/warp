using Warp.Core.Enums;

namespace Warp.Core.Models;

/// <summary>
/// One external queue or topic on the dashboard's Queues page (#441): received from, sent to, or both. Broker-neutral:
/// <see cref="Kind"/> is the broker's own string.
/// </summary>
public sealed class BridgeQueueModel
{
    /// <summary>A short stable id of the kind and address, used in the page's links.</summary>
    public string Id { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    public string Address { get; set; } = string.Empty;

    /// <summary>The listeners that receive from it (usually one; several when several applications listen).</summary>
    public IReadOnlyList<BridgeListenerModel> Listeners { get; set; } = [];

    /// <summary>True when a bridge send targets it.</summary>
    public bool SentTo { get; set; }

    /// <summary>The numbers over the requested window.</summary>
    public BridgeQueueStatsModel Stats { get; set; } = new();

    /// <summary>The latest depth a listener read from the broker; null when no listener polls it or the broker cannot tell.</summary>
    public BridgeQueueDepthModel? Depth { get; set; }
}

/// <summary>A queue's depth as last read from the broker (approximate), and when.</summary>
public sealed class BridgeQueueDepthModel
{
    public long Messages { get; set; }

    /// <summary>Received but not yet acknowledged; null when the broker does not report it.</summary>
    public long? InFlight { get; set; }

    /// <summary>Age of the oldest waiting message; null when the broker does not report it (SQS does not, without CloudWatch).</summary>
    public double? OldestMessageAgeMs { get; set; }

    public DateTime MeasuredAt { get; set; }
}

/// <summary>A queue's numbers over a window, from its time-bucketed counters.</summary>
public sealed class BridgeQueueStatsModel
{
    /// <summary>Messages turned into jobs.</summary>
    public long Received { get; set; }

    /// <summary>Messages dropped as already received (the inbox).</summary>
    public long Duplicates { get; set; }

    /// <summary>Messages no mapper could map, left at the broker.</summary>
    public long Unmapped { get; set; }

    /// <summary>Receives that failed (the broker call threw).</summary>
    public long ReceiveFailures { get; set; }

    /// <summary>Messages sent.</summary>
    public long Sent { get; set; }

    /// <summary>Sends that failed (the job retries or fails).</summary>
    public long SendFailures { get; set; }

    /// <summary>Median time a received message waited in the external queue (sent time to receive), at bucket resolution.</summary>
    public double? WaitP50Ms { get; set; }

    public double? WaitP95Ms { get; set; }

    /// <summary>Median time a send took.</summary>
    public double? SendP50Ms { get; set; }

    public double? SendP95Ms { get; set; }
}

/// <summary>One time bucket of a queue's series. <see cref="Minutes"/> is the bucket's length (fine, hourly or daily tier).</summary>
public sealed class BridgeQueuePointModel
{
    public DateTime Start { get; set; }

    public int Minutes { get; set; }

    public long Received { get; set; }

    public long Duplicates { get; set; }

    public long Unmapped { get; set; }

    public long ReceiveFailures { get; set; }

    public long Sent { get; set; }

    public long SendFailures { get; set; }
}

/// <summary>The wait for a worker on a Warp queue a listener feeds (§8.26 queue-wait), over the same window.</summary>
public sealed class BridgeWarpQueueWaitModel
{
    public string Queue { get; set; } = string.Empty;

    /// <summary>Jobs claimed from the queue in the window (all jobs on it, not only the received ones).</summary>
    public long Claimed { get; set; }

    public double? WaitP50Ms { get; set; }

    public double? WaitP95Ms { get; set; }
}

/// <summary>A queue's detail: its row, its series over the window, and the wait on the Warp queues it feeds.</summary>
public sealed class BridgeQueueDetailModel
{
    public BridgeQueueModel Queue { get; set; } = new();

    public DateTime From { get; set; }

    public DateTime To { get; set; }

    public IReadOnlyList<BridgeQueuePointModel> Points { get; set; } = [];

    public IReadOnlyList<BridgeWarpQueueWaitModel> WarpQueues { get; set; } = [];
}

/// <summary>One message a listener received, from the inbox row written with its job. Identity and timing only, no payload.</summary>
public sealed class BridgeReceivedMessageModel
{
    public DateTime ReceivedAt { get; set; }

    /// <summary>The type name the mapper matched.</summary>
    public string? TypeName { get; set; }

    public Guid? JobId { get; set; }

    /// <summary>The job's current state; null once the job row is gone (cleaned up or deleted).</summary>
    public State? JobState { get; set; }

    /// <summary>The job's type (assembly-qualified, as stored); null once the job row is gone.</summary>
    public string? JobType { get; set; }

    /// <summary>How long the message waited at the broker (received minus sent), when the broker said when it was sent.</summary>
    public double? WaitMs { get; set; }

    /// <summary>The broker's message id.</summary>
    public string? MessageId { get; set; }
}

/// <summary>A page of a queue's received messages, newest first; <see cref="Next"/> fetches the older ones.</summary>
public sealed class BridgeReceivedPageModel
{
    public IReadOnlyList<BridgeReceivedMessageModel> Items { get; set; } = [];

    /// <summary>The cursor for the next (older) page; null when there is none.</summary>
    public string? Next { get; set; }
}

/// <summary>One message a bridge sent, from the sent-list row the send-stats flusher wrote. Identity and timing only.</summary>
public sealed class BridgeSentMessageModel
{
    public DateTime SentAt { get; set; }

    /// <summary>The type attribute's value the send wrote.</summary>
    public string? TypeName { get; set; }

    /// <summary>The send job.</summary>
    public Guid JobId { get; set; }

    /// <summary>The send job's current state; null once its row is gone.</summary>
    public State? JobState { get; set; }

    /// <summary>The send job's type (assembly-qualified, as stored); null once its row is gone.</summary>
    public string? JobType { get; set; }

    /// <summary>How long the send took.</summary>
    public int? SendMs { get; set; }

    /// <summary>The broker's message id.</summary>
    public string? MessageId { get; set; }
}

/// <summary>A page of a queue's sent messages, newest first; <see cref="Next"/> fetches the older ones.</summary>
public sealed class BridgeSentPageModel
{
    public IReadOnlyList<BridgeSentMessageModel> Items { get; set; } = [];

    public string? Next { get; set; }
}
