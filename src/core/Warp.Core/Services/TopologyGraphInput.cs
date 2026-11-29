using Warp.Core.Enums;

namespace Warp.Core.Services;

internal sealed record TopologyJobRow(
    Guid Id,
    JobKind Kind,
    string? Type,
    string? HandlerType,
    State State,
    Guid? ParentJobId,
    Guid? SpawnedByJobId,
    Guid? TraceId,
    DateTime CreateTime,
    DateTime ScheduleTime,
    string? Application,
    string Queue = "default");

internal sealed record TopologyParentRow(Guid Id, JobKind Kind, string? Type, string? HandlerType, Guid? ParentJobId);

internal sealed record TopologyExecution(DateTime Timestamp, double DurationMs);

internal sealed record TopologyEndpointCall(
    Guid Id,
    Guid TraceId,
    string Method,
    string RouteTemplate,
    string? Application,
    DateTime Timestamp,
    AdapterCallOutcome Outcome,
    double DurationMs);

internal sealed record TopologyAdapterCall(
    Guid Id,
    string AdapterName,
    string Operation,
    string? Application,
    DateTime Timestamp,
    AdapterCallOutcome Outcome,
    double DurationMs,
    string? TraceId);

/// <summary>
/// How an adapter's rows relate to its counters over the hour-snapped window. <see cref="Scale"/> = counter
/// successes ÷ success rows (failures are never sampled), 1 when every row was kept.
/// </summary>
internal sealed record TopologySampling(double Scale, bool SuccessesNotRecorded, bool LowerBound);

/// <summary>An endpoint's counter totals over the hour-snapped window, and whether its rows are sampled or trimmed.</summary>
internal sealed record TopologyEndpointCounters(long Calls, long Errors, bool Sampled, bool LowerBound);

/// <summary>One <c>ExecuteWebhookDelivery</c> run and the delivery it worked on.</summary>
internal sealed record TopologyWebhookRun(Guid DeliveryId, string EventType, WebhookDeliveryStatus Status);

internal sealed class TopologyGraphInput
{
    /// <summary>The window's jobs (after the row cap).</summary>
    public IReadOnlyList<TopologyJobRow> Jobs { get; init; } = [];

    /// <summary>Parents referenced by the window's jobs that are not themselves in the window.</summary>
    public IReadOnlyList<TopologyParentRow> OutsideParents { get; init; } = [];

    /// <summary>The kind of every further ancestor the identity rule needs (a parent's own parent).</summary>
    public IReadOnlyDictionary<Guid, JobKind> AncestorKinds { get; init; } = new Dictionary<Guid, JobKind>();

    /// <summary>The latest terminal execution per job id.</summary>
    public IReadOnlyDictionary<Guid, TopologyExecution> Executions { get; init; } = new Dictionary<Guid, TopologyExecution>();

    /// <summary>Recurring job name per root job id that a recurring schedule fired.</summary>
    public IReadOnlyDictionary<Guid, string> RecurringByJob { get; init; } = new Dictionary<Guid, string>();

    /// <summary>The first endpoint call per trace id.</summary>
    public IReadOnlyDictionary<Guid, TopologyEndpointCall> EndpointByTrace { get; init; } = new Dictionary<Guid, TopologyEndpointCall>();

    /// <summary>Endpoint counters by <c>"{METHOD} {route}"</c>; every endpoint with traffic in the window, used or not.</summary>
    public IReadOnlyDictionary<string, TopologyEndpointCounters> EndpointCounters { get; init; } = new Dictionary<string, TopologyEndpointCounters>(StringComparer.Ordinal);

    /// <summary>Outbound calls in the covered window (<c>warp-webhooks</c> excluded: those are the webhook nodes).</summary>
    public IReadOnlyList<TopologyAdapterCall> AdapterCalls { get; init; } = [];

    /// <summary>The call rows hit their cap: only the newest were loaded, so every call count is a lower bound.</summary>
    public bool AdapterRowsTruncated { get; init; }

    /// <summary>Sampling and trimming per adapter name.</summary>
    public IReadOnlyDictionary<string, TopologySampling> AdapterSampling { get; init; } = new Dictionary<string, TopologySampling>(StringComparer.Ordinal);

    /// <summary>The webhook delivery behind each executor job in the window.</summary>
    public IReadOnlyDictionary<Guid, TopologyWebhookRun> WebhookRuns { get; init; } = new Dictionary<Guid, TopologyWebhookRun>();

    /// <summary>Deliveries created in the window per event type, by status.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<WebhookDeliveryStatus, long>> WebhookStatuses { get; init; } = new Dictionary<string, IReadOnlyDictionary<WebhookDeliveryStatus, long>>(StringComparer.Ordinal);
}
