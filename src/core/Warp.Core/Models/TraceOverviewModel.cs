namespace Warp.Core.Models;

/// <summary>
/// Everything for one trace id (§8.28), unioned from the rows Warp already persists — the browser request
/// (<c>ClientEventLog</c>), the server endpoint call (<c>EndpointCallLog</c>), the jobs (<c>Job</c>), and the
/// outbound calls those jobs made (<c>AdapterCallLog</c>). Each is already a span (trace id + start + duration
/// + status); no separate span store. Powers the single-screen trace view.
/// </summary>
public sealed class TraceOverviewModel
{
    public Guid TraceId { get; init; }

    /// <summary>Every span for the trace, ordered by start time.</summary>
    public IReadOnlyList<TraceSpanModel> Spans { get; init; } = [];

    public int JobCount { get; init; }

    public int EndpointCount { get; init; }

    public int AdapterCount { get; init; }

    public int ClientCount { get; init; }

    /// <summary>Broker spans: the external queues a received job waited in, and the targets of send jobs (#441).</summary>
    public int BrokerCount { get; init; }

    public int ErrorCount { get; init; }

    /// <summary>True when any source hit the per-source span cap and the trace is only partially shown.</summary>
    public bool IsTruncated { get; init; }
}

/// <summary>
/// One span on the unified trace view. <see cref="Source"/> discriminates the origin row
/// (<c>client</c>/<c>endpoint</c>/<c>job</c>/<c>adapter</c>); <see cref="ParentId"/> links a job to its
/// spawning job (<c>SpawnedByJobId</c>) for the DAG. <see cref="DurationMs"/> is null only when timing is
/// unavailable (a job whose terminal <c>JobLog</c> has aged out or that hasn't finished — see spec).
/// </summary>
public sealed class TraceSpanModel
{
    public string Source { get; init; } = string.Empty;

    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    public DateTime StartTime { get; init; }

    public double? DurationMs { get; init; }

    public string Status { get; init; } = string.Empty;

    /// <summary>True when this span's status represents a failure (drives error highlighting).</summary>
    public bool IsError { get; init; }

    public Guid? ParentId { get; init; }

    /// <summary>
    /// For a <c>broker</c> span (a bridge's external queue or topic, #441): the broker's kind (<c>sqs</c>);
    /// <see cref="Name"/> is then its address. Null on every other source.
    /// </summary>
    public string? BrokerKind { get; init; }

    /// <summary>
    /// For a received job's <c>broker</c> span: the envelope the message came through before the queue (an SNS topic),
    /// its kind (<c>sns</c>). Null when it came straight to the queue.
    /// </summary>
    public string? BrokerViaKind { get; init; }

    /// <summary>For a received job's <c>broker</c> span: the envelope's address (the topic ARN), with <see cref="BrokerViaKind"/>.</summary>
    public string? BrokerViaAddress { get; init; }
}
