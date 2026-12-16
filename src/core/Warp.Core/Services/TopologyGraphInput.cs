using Warp.Core.Data;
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

// How an adapter's rows relate to its counters over the hour-snapped window. Scale = counter
// successes ÷ success rows (failures are never sampled), 1 when every row was kept.
internal sealed record TopologySampling(double Scale, bool SuccessesNotRecorded, bool LowerBound);

// An endpoint's counter totals over the hour-snapped window, and whether its rows are sampled or trimmed.
internal sealed record TopologyEndpointStats(long Successes, long Failures, string? Application, TopologySampling Sampling);

// One `ExecuteWebhookDelivery` run and the delivery it worked on.
internal sealed record TopologyWebhookRun(Guid DeliveryId, string EventType, WebhookDeliveryStatus Status);

internal sealed class TopologyGraphInput
{
    // The window's jobs (after the row cap).
    public IReadOnlyList<TopologyJobRow> Jobs { get; init; } = [];

    // Parents referenced by the window's jobs that are not themselves in the window.
    public IReadOnlyList<TopologyParentRow> OutsideParents { get; init; } = [];

    // The kind of every further ancestor the identity rule needs (a parent's own parent).
    public IReadOnlyDictionary<Guid, JobKind> AncestorKinds { get; init; } = new Dictionary<Guid, JobKind>();

    // The latest terminal execution per job id.
    public IReadOnlyDictionary<Guid, TopologyExecution> Executions { get; init; } = new Dictionary<Guid, TopologyExecution>();

    // Recurring job name per root job id that a recurring schedule fired.
    public IReadOnlyDictionary<Guid, string> RecurringByJob { get; init; } = new Dictionary<Guid, string>();

    // The endpoint calls per trace id, oldest first (a trace can cross several services' requests).
    public IReadOnlyDictionary<Guid, IReadOnlyList<TopologyEndpointCall>> EndpointCallsByTrace { get; init; } = new Dictionary<Guid, IReadOnlyList<TopologyEndpointCall>>();

    // Endpoint counters by `"{METHOD} {route}"`; every endpoint with traffic in the window, used or not.
    public IReadOnlyDictionary<string, TopologyEndpointStats> EndpointStats { get; init; } = new Dictionary<string, TopologyEndpointStats>(StringComparer.Ordinal);

    // Outbound calls in the covered window (`warp-webhooks` excluded: those are the webhook nodes).
    public IReadOnlyList<TopologyAdapterCall> AdapterCalls { get; init; } = [];

    // The call rows hit their cap: only the newest were loaded, so every call count is a lower bound.
    public bool AdapterRowsTruncated { get; init; }

    // Sampling and trimming per adapter name.
    public IReadOnlyDictionary<string, TopologySampling> AdapterSampling { get; init; } = new Dictionary<string, TopologySampling>(StringComparer.Ordinal);

    // The webhook delivery behind each executor job in the window.
    public IReadOnlyDictionary<Guid, TopologyWebhookRun> WebhookRuns { get; init; } = new Dictionary<Guid, TopologyWebhookRun>();

    // Deliveries created in the window per event type, by status.
    public IReadOnlyDictionary<string, IReadOnlyDictionary<WebhookDeliveryStatus, long>> WebhookStatuses { get; init; } = new Dictionary<string, IReadOnlyDictionary<WebhookDeliveryStatus, long>>(StringComparer.Ordinal);

    // One spelling per type name where the database holds two as one; null keeps every name as it is.
    public StoreKeySpellings? Spellings { get; init; }
}
