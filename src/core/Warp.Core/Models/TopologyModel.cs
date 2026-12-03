namespace Warp.Core.Models;

/// <summary>
/// The system drawn as a graph over a time window (§8.35), aggregated from the rows Warp already persists — the
/// aggregate of the per-trace view (§8.28). Nodes are entry points, messages, batches and job/handler types;
/// edges are "X led to Y" with throughput, error rate and timing. Names and numbers only, never payloads (§1.2).
/// </summary>
public sealed record TopologyModel
{
    public DateTime From { get; init; }

    public DateTime To { get; init; }

    /// <summary>The start of the span the graph actually covers: <see cref="From"/> unless the row cap was reached (<see cref="Truncated"/>), then the oldest job included.</summary>
    public DateTime CoveredFrom { get; init; }

    /// <summary>True when the requested start was moved forward to the job retention (<c>JobExpirationTimeout</c>).</summary>
    public bool RetentionClamped { get; init; }

    /// <summary>True when the window held more jobs than the row cap; the graph then covers <see cref="CoveredFrom"/> to <see cref="To"/>.</summary>
    public bool Truncated { get; init; }

    /// <summary>True when the covered window held more outbound-call rows than their cap; the newest are drawn.</summary>
    public bool AdapterRowsTruncated { get; init; }

    /// <summary>The job row cap the request ran with.</summary>
    public int MaxJobRows { get; init; }

    /// <summary>How long completed jobs are kept (the window cap), in seconds.</summary>
    public long RetentionSeconds { get; init; }

    /// <summary>The application filter the graph was cut to (its lane plus one hop), or null for every lane.</summary>
    public string? Application { get; init; }

    /// <summary>Every application with a lane in the unfiltered graph, for the application picker.</summary>
    public IReadOnlyList<string> Applications { get; init; } = [];

    /// <summary>Job nodes folded into a per-lane <c>{other}</c> node to stay under the node cap.</summary>
    public int FoldedNodes { get; init; }

    public IReadOnlyList<TopologyNodeModel> Nodes { get; init; } = [];

    public IReadOnlyList<TopologyEdgeModel> Edges { get; init; } = [];

    /// <summary>The previous window of equal length, when asked for with <c>compare=previous</c>.</summary>
    public TopologyCompareModel? Compare { get; init; }
}

/// <summary>The previous window's numbers, keyed like the current graph so the page can draw deltas, new and vanished edges.</summary>
public sealed record TopologyCompareModel
{
    public DateTime From { get; init; }

    public DateTime To { get; init; }

    public bool Truncated { get; init; }

    /// <summary>By node id.</summary>
    public IReadOnlyDictionary<string, TopologySnapshotModel> Nodes { get; init; } = new Dictionary<string, TopologySnapshotModel>(StringComparer.Ordinal);

    /// <summary>By <c>"{source}->{target}:{kind}"</c>.</summary>
    public IReadOnlyDictionary<string, TopologySnapshotModel> Edges { get; init; } = new Dictionary<string, TopologySnapshotModel>(StringComparer.Ordinal);
}

public sealed record TopologySnapshotModel(long Count, double? ErrorRate, double? P95Ms);

/// <summary>Node badges, each from one cheap read and shown only where its key names the node exactly.</summary>
public sealed record TopologyBadgesModel
{
    /// <summary>The worst state of the enabled SLOs scoped to this job type or one of its queues (<c>SloState</c> name).</summary>
    public string? Slo { get; init; }

    /// <summary>A circuit breaker on this job/handler's default group is open.</summary>
    public bool CircuitOpen { get; init; }

    /// <summary>Unresolved error groups whose culprit is this node.</summary>
    public long OpenIssues { get; init; }

    /// <summary>Jobs waiting in this node's queue(s), from the last backlog sample (queue-global, shared with other types).</summary>
    public long? Backlog { get; init; }
}

/// <summary>One node of the topology graph. <see cref="Id"/> is <c>{kind}:{full name}</c>.</summary>
public sealed record TopologyNodeModel
{
    public string Id { get; init; } = string.Empty;

    /// <summary>See <see cref="TopologyNodeKinds"/>.</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>Short display name (type name without namespace and assembly).</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>The name as stored (<c>Job.Type</c>, <c>Job.HandlerType</c>, method + route template, recurring job name).</summary>
    public string FullName { get; init; } = string.Empty;

    /// <summary>The node's lane: the executing application for a job/handler node, else the publisher, endpoint owner or caller.</summary>
    public string? Application { get; init; }

    /// <summary>Adapter nodes: the adapter's name (an adapter name may itself contain dots, so it is not split from the operation).</summary>
    public string? Adapter { get; init; }

    /// <summary>Broker nodes: the queue's id on the Bridges page (<c>/bridges/{id}</c>).</summary>
    public string? QueueId { get; init; }

    /// <summary>Other applications that also execute this job/handler in the window.</summary>
    public IReadOnlyList<string> OtherApplications { get; init; } = [];

    /// <summary>Job nodes: <c>type</c> when the node is a job type, <c>handler</c> when it is a message handler (routed jobs).</summary>
    public string? IdentifiedBy { get; init; }

    /// <summary>Job nodes: the queues its jobs ran on.</summary>
    public IReadOnlyList<string> Queues { get; init; } = [];

    public TopologyBadgesModel? Badges { get; init; }

    public long Count { get; init; }

    public long Errors { get; init; }

    /// <summary>Errors over finished executions (completed + failed), or over calls for an endpoint. Null when nothing finished.</summary>
    public double? ErrorRate { get; init; }

    /// <summary>The denominator of <see cref="ErrorRate"/>: completed + failed jobs, calls, or settled deliveries (deleted jobs are not counted).</summary>
    public long Finished { get; init; }

    public double? P50Ms { get; init; }

    public double? P95Ms { get; init; }

    /// <summary>Jobs not yet finished (enqueued, scheduled, awaiting, processing).</summary>
    public long InFlight { get; init; }

    /// <summary>Where the numbers come from: <c>rows</c>, the window's rows (call counts scaled by the counter/row keep ratio where sampled).</summary>
    public string StatsSource { get; init; } = TopologyStatsSources.Rows;

    /// <summary>Call counts scaled up from sampled rows (an adapter whose successful rows are sampled).</summary>
    public bool Estimated { get; init; }

    /// <summary>Retention trimmed this node's call rows inside the window, so its row-based numbers are lower bounds.</summary>
    public bool LowerBound { get; init; }

    /// <summary>The counters saw successful calls but no successful row was kept (<c>FailuresOnly</c> or <c>SampleRate = 0</c>): only failures are drawn.</summary>
    public bool SuccessesNotRecorded { get; init; }

    /// <summary>Webhook nodes: executor runs (attempts) in the window.</summary>
    public long? Attempts { get; init; }

    /// <summary>Webhook nodes: deliveries created in the window by status (<c>Pending</c>, <c>Delivered</c>, ...).</summary>
    public IReadOnlyDictionary<string, long>? Statuses { get; init; }
}

/// <summary>One "source led to target" edge. Numbers describe the TARGET rows reached through this edge.</summary>
public sealed record TopologyEdgeModel
{
    public string Source { get; init; } = string.Empty;

    public string Target { get; init; } = string.Empty;

    /// <summary>See <see cref="TopologyEdgeKinds"/>.</summary>
    public string Kind { get; init; } = string.Empty;

    public long Count { get; init; }

    public long Errors { get; init; }

    public double? ErrorRate { get; init; }

    /// <summary>The denominator of <see cref="ErrorRate"/> (see the node's).</summary>
    public long Finished { get; init; }

    public double? P50Ms { get; init; }

    public double? P95Ms { get; init; }

    public double? QueueWaitP50Ms { get; init; }

    public double? QueueWaitP95Ms { get; init; }

    public long InFlight { get; init; }

    /// <summary>True when derived from a row link (parent id, recurring log, trace id); false for time-overlap attribution.</summary>
    public bool Exact { get; init; } = true;

    /// <summary>True when the count was scaled from sampled rows.</summary>
    public bool Estimated { get; init; }

    /// <summary>True when sampling or retention dropped rows inside the window, so the count is a lower bound.</summary>
    public bool LowerBound { get; init; }

    /// <summary>Webhook edges: executor runs (attempts, retries included) behind <see cref="Count"/> deliveries.</summary>
    public long? Attempts { get; init; }
}

public static class TopologyNodeKinds
{
    public const string Endpoint = "endpoint";
    public const string Recurring = "recurring";
    public const string External = "external";
    public const string Message = "message";
    public const string Batch = "batch";
    public const string Job = "job";
    public const string Adapter = "adapter";
    public const string Webhook = "webhook";

    /// <summary>A broker queue a bridge listener receives from (#441), drawn as an entry. <c>Adapter</c> holds the broker kind.</summary>
    public const string BrokerSource = "broker-source";

    /// <summary>A broker queue or topic a bridge sends to (#441), drawn on the outside. <c>Adapter</c> holds the broker kind.</summary>
    public const string BrokerTarget = "broker-target";
}

public static class TopologyEdgeKinds
{
    /// <summary>A job published this job, message or batch (<c>SpawnedByJobId</c>).</summary>
    public const string Published = "published";

    /// <summary>A message was routed to this handler job (<c>ParentJobId</c>, parent is a message).</summary>
    public const string Routed = "routed";

    /// <summary>A batch holds this job (<c>ParentJobId</c>, parent is a batch).</summary>
    public const string Batch = "batch";

    /// <summary>A continuation of a parent job (<c>ParentJobId</c>, parent is a job).</summary>
    public const string Continuation = "continuation";

    /// <summary>A recurring schedule fired this job (<c>RecurringJobLog</c>).</summary>
    public const string Recurring = "recurring";

    /// <summary>An endpoint request started this root job (same trace id).</summary>
    public const string Endpoint = "endpoint";

    /// <summary>A root job with no attributable source.</summary>
    public const string External = "external";

    /// <summary>An outbound adapter call, attributed to its job by trace id and time overlap (approximate).</summary>
    public const string Call = "call";

    /// <summary>A webhook delivery sent by a job or request (the executor job is collapsed into the webhook node).</summary>
    public const string Webhook = "webhook";

    /// <summary>A bridge send job type sent its messages to this broker queue or topic (from the registration).</summary>
    public const string Sent = "sent";

    /// <summary>A bridge listener turned this broker queue's messages into these jobs (from the registration; not exact).</summary>
    public const string Received = "received";
}

public static class TopologyStatsSources
{
    public const string Rows = "rows";
}
