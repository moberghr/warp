using Warp.Core.Enums;
using Warp.Core.Models;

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
    string? Application);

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
}

/// <summary>
/// Pure: turns the rows <see cref="TopologyQueryService{TContext}"/> loaded into nodes and edges (§8.35). A job's
/// source is, in order: its <c>ParentJobId</c> parent (message ⇒ routed, batch ⇒ batch, job ⇒ continuation), its
/// <c>SpawnedByJobId</c> parent (published), and for a root job the recurring schedule that fired it, the endpoint
/// request of its trace, or the synthetic external node. A parent that has aged out also falls back to external.
/// </summary>
internal static class TopologyGraphBuilder
{
    public const string ExternalId = TopologyNodeKinds.External;

    public static (IReadOnlyList<TopologyNodeModel> Nodes, IReadOnlyList<TopologyEdgeModel> Edges) Build(TopologyGraphInput input)
    {
        var parents = input.OutsideParents.ToDictionary(x => x.Id);
        foreach (var job in input.Jobs)
        {
            parents[job.Id] = new TopologyParentRow(job.Id, job.Kind, job.Type, job.HandlerType, job.ParentJobId);
        }

        JobKind? KindOf(Guid id)
        {
            if (parents.TryGetValue(id, out var row))
            {
                return row.Kind;
            }

            return input.AncestorKinds.TryGetValue(id, out var kind) ? kind : null;
        }

        var nodes = new Dictionary<string, NodeAccumulator>(StringComparer.Ordinal);
        var edges = new Dictionary<(string Source, string Target), EdgeAccumulator>();

        foreach (var job in input.Jobs)
        {
            var (kind, fullName) = Identity(job.Kind, job.Type, job.HandlerType, job.ParentJobId, KindOf);
            var target = Node(nodes, kind, fullName);
            var execution = input.Executions.GetValueOrDefault(job.Id);
            target.Add(job, execution);

            var (source, edgeKind) = ResolveSource(job, parents, KindOf, input, nodes);
            source.AddSourceOf(job);
            Edge(edges, source.Id, target.Id, edgeKind).Add(job, execution);
        }

        var nodeModels = nodes.Values
            .OrderBy(x => x.Id, StringComparer.Ordinal)
            .Select(x => x.ToModel())
            .ToList();
        var edgeModels = edges.Values
            .OrderBy(x => x.Source, StringComparer.Ordinal)
            .ThenBy(x => x.Target, StringComparer.Ordinal)
            .Select(x => x.ToModel())
            .ToList();

        return (nodeModels, edgeModels);
    }

    /// <summary>
    /// A message-routed job is identified by its handler (one message type fans out to several handlers); every
    /// other job by its type. Routed = its <c>ParentJobId</c> parent is a message.
    /// </summary>
    public static (string Kind, string FullName) Identity(JobKind kind, string? type, string? handlerType, Guid? parentJobId, Func<Guid, JobKind?> kindOf) => kind switch
    {
        JobKind.Message => (TopologyNodeKinds.Message, type ?? "Message"),
        JobKind.Batch => (TopologyNodeKinds.Batch, type ?? "Batch"),
        _ when handlerType is not null && parentJobId is { } parent && kindOf(parent) == JobKind.Message => (TopologyNodeKinds.Job, handlerType),
        _ => (TopologyNodeKinds.Job, type ?? "Job"),
    };

    /// <summary>The type name without namespace, generic arguments or assembly: <c>Shop.Jobs.SendInvoice, Shop</c> ⇒ <c>SendInvoice</c>.</summary>
    public static string ShortName(string fullName)
    {
        var end = fullName.Length;
        var depth = 0;
        for (var i = 0; i < fullName.Length; i++)
        {
            var c = fullName[i];
            if (c == '[')
            {
                depth++;
            }
            else if (c == ']')
            {
                depth--;
            }
            else if ((c == ',' || (c == '`' && depth == 0)) && depth == 0)
            {
                end = i;
                break;
            }
        }

        var name = fullName[..end].Trim();
        var bracket = name.IndexOf('[', StringComparison.Ordinal);
        if (bracket > 0)
        {
            name = name[..bracket];
        }

        var lastDot = name.LastIndexOfAny(['.', '+']);

        return lastDot >= 0 && lastDot < name.Length - 1 ? name[(lastDot + 1)..] : name;
    }

    /// <summary>Nearest-rank percentile of an ascending list; null when empty.</summary>
    public static double? Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0)
        {
            return null;
        }

        var rank = (int)Math.Ceiling(p * sorted.Count);

        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }

    private static (NodeAccumulator Source, string EdgeKind) ResolveSource(
        TopologyJobRow job,
        Dictionary<Guid, TopologyParentRow> parents,
        Func<Guid, JobKind?> kindOf,
        TopologyGraphInput input,
        Dictionary<string, NodeAccumulator> nodes)
    {
        if (job.ParentJobId is { } parentId)
        {
            if (!parents.TryGetValue(parentId, out var parent))
            {
                return (Node(nodes, TopologyNodeKinds.External, ExternalId), TopologyEdgeKinds.External);
            }

            var edgeKind = parent.Kind switch
            {
                JobKind.Message => TopologyEdgeKinds.Routed,
                JobKind.Batch => TopologyEdgeKinds.Batch,
                _ => TopologyEdgeKinds.Continuation,
            };

            return (ParentNode(parent, kindOf, nodes), edgeKind);
        }

        if (job.SpawnedByJobId is { } spawnedBy)
        {
            return parents.TryGetValue(spawnedBy, out var publisher)
                ? (ParentNode(publisher, kindOf, nodes), TopologyEdgeKinds.Published)
                : (Node(nodes, TopologyNodeKinds.External, ExternalId), TopologyEdgeKinds.External);
        }

        if (input.RecurringByJob.TryGetValue(job.Id, out var recurring))
        {
            return (Node(nodes, TopologyNodeKinds.Recurring, recurring), TopologyEdgeKinds.Recurring);
        }

        if (job.TraceId is { } traceId && input.EndpointByTrace.TryGetValue(traceId, out var call))
        {
            var endpoint = Node(nodes, TopologyNodeKinds.Endpoint, $"{call.Method} {call.RouteTemplate}");
            endpoint.AddCall(call);

            return (endpoint, TopologyEdgeKinds.Endpoint);
        }

        return (Node(nodes, TopologyNodeKinds.External, ExternalId), TopologyEdgeKinds.External);
    }

    private static NodeAccumulator ParentNode(TopologyParentRow parent, Func<Guid, JobKind?> kindOf, Dictionary<string, NodeAccumulator> nodes)
    {
        var (kind, fullName) = Identity(parent.Kind, parent.Type, parent.HandlerType, parent.ParentJobId, kindOf);

        return Node(nodes, kind, fullName);
    }

    private static NodeAccumulator Node(Dictionary<string, NodeAccumulator> nodes, string kind, string fullName)
    {
        var id = string.Equals(kind, TopologyNodeKinds.External, StringComparison.Ordinal) ? ExternalId : $"{kind}:{fullName}";
        if (!nodes.TryGetValue(id, out var node))
        {
            node = new NodeAccumulator(id, kind, fullName);
            nodes[id] = node;
        }

        return node;
    }

    private static EdgeAccumulator Edge(Dictionary<(string Source, string Target), EdgeAccumulator> edges, string source, string target, string kind)
    {
        if (!edges.TryGetValue((source, target), out var edge))
        {
            edge = new EdgeAccumulator(source, target, kind);
            edges[(source, target)] = edge;
        }

        return edge;
    }

    private static double? Rate(long errors, long denominator) => denominator == 0 ? null : (double)errors / denominator;

    private sealed class Stats
    {
        private readonly List<double> _durations = [];
        private readonly List<double> _queueWaits = [];

        public long Count { get; private set; }

        public long Errors { get; private set; }

        public long Executed { get; private set; }

        public long InFlight { get; private set; }

        public double? P50 { get; private set; }

        public double? P95 { get; private set; }

        public double? QueueWaitP50 { get; private set; }

        public double? QueueWaitP95 { get; private set; }

        public void Add(TopologyJobRow job, TopologyExecution? execution)
        {
            Count++;
            if (job.State is not (State.Completed or State.Failed or State.Deleted))
            {
                InFlight++;

                return;
            }

            if (job.State is State.Completed or State.Failed)
            {
                Executed++;
            }

            if (job.State == State.Failed)
            {
                Errors++;
            }

            if (execution is null)
            {
                return;
            }

            _durations.Add(execution.DurationMs);

            // ScheduleTime is reset on requeue, so this is the last attempt's wait, like the qwait counters.
            var start = execution.Timestamp.AddMilliseconds(-execution.DurationMs);
            _queueWaits.Add(Math.Max(0, (start - job.ScheduleTime).TotalMilliseconds));
        }

        public void AddCall(TopologyEndpointCall call)
        {
            Count++;
            Executed++;
            if (call.Outcome != AdapterCallOutcome.Success)
            {
                Errors++;
            }

            _durations.Add(call.DurationMs);
        }

        public void Seal()
        {
            _durations.Sort();
            _queueWaits.Sort();
            P50 = Percentile(_durations, 0.50);
            P95 = Percentile(_durations, 0.95);
            QueueWaitP50 = Percentile(_queueWaits, 0.50);
            QueueWaitP95 = Percentile(_queueWaits, 0.95);
        }
    }

    private sealed class NodeAccumulator(string id, string kind, string fullName)
    {
        private readonly Stats _stats = new();
        private readonly Dictionary<string, int> _applications = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> _calls = [];

        public string Id { get; } = id;

        // A job/message/batch node's numbers are its own rows. An endpoint node's are its calls. A recurring or
        // external node has no row of its own: it is described by the jobs it started.
        public void Add(TopologyJobRow job, TopologyExecution? execution)
        {
            _stats.Add(job, execution);
            CountApplication(job.Application);
        }

        public void AddSourceOf(TopologyJobRow job)
        {
            if (string.Equals(kind, TopologyNodeKinds.Recurring, StringComparison.Ordinal) || string.Equals(kind, TopologyNodeKinds.External, StringComparison.Ordinal))
            {
                _stats.Add(job, execution: null);
            }
        }

        public void AddCall(TopologyEndpointCall call)
        {
            if (_calls.Add(call.Id))
            {
                _stats.AddCall(call);
                CountApplication(call.Application);
            }
        }

        public TopologyNodeModel ToModel()
        {
            _stats.Seal();

            return new TopologyNodeModel
            {
                Id = Id,
                Kind = kind,
                Name = string.Equals(kind, TopologyNodeKinds.Job, StringComparison.Ordinal)
                    || string.Equals(kind, TopologyNodeKinds.Message, StringComparison.Ordinal)
                    || string.Equals(kind, TopologyNodeKinds.Batch, StringComparison.Ordinal)
                        ? ShortName(fullName)
                        : fullName,
                FullName = fullName,
                Application = _applications.Count == 0 ? null : _applications.MaxBy(x => x.Value).Key,
                Count = _stats.Count,
                Errors = _stats.Errors,
                ErrorRate = Rate(_stats.Errors, _stats.Executed),
                P50Ms = _stats.P50,
                P95Ms = _stats.P95,
                InFlight = _stats.InFlight,
            };
        }

        private void CountApplication(string? application)
        {
            if (application is not null)
            {
                _applications[application] = _applications.GetValueOrDefault(application) + 1;
            }
        }
    }

    private sealed class EdgeAccumulator(string source, string target, string kind)
    {
        private readonly Stats _stats = new();

        public string Source { get; } = source;

        public string Target { get; } = target;

        public void Add(TopologyJobRow job, TopologyExecution? execution) => _stats.Add(job, execution);

        public TopologyEdgeModel ToModel()
        {
            _stats.Seal();

            return new TopologyEdgeModel
            {
                Source = Source,
                Target = Target,
                Kind = kind,
                Count = _stats.Count,
                Errors = _stats.Errors,
                ErrorRate = Rate(_stats.Errors, _stats.Executed),
                P50Ms = _stats.P50,
                P95Ms = _stats.P95,
                QueueWaitP50Ms = _stats.QueueWaitP50,
                QueueWaitP95Ms = _stats.QueueWaitP95,
                InFlight = _stats.InFlight,
            };
        }
    }
}
