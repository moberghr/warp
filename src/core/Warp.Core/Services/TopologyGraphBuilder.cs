using System.Text.RegularExpressions;
using Warp.Core.Data;
using Warp.Core.Enums;
using Warp.Core.Models;

namespace Warp.Core.Services;

// Pure: turns the rows TopologyQueryService{TContext} loaded into nodes and edges (§8.35).
// - A job's source is, in order: its `ParentJobId` parent (message ⇒ routed, batch ⇒ batch, job ⇒
// continuation), its `SpawnedByJobId` parent (published), and for a root job the recurring schedule that
// fired it, the endpoint request of its trace, or the synthetic external node. A parent that has aged out also
// falls back to external. All exact.
// - An `ExecuteWebhookDelivery` job is not a node: its delivery's event type is the webhook node, and the
// delivery's sender (the source of its first executor run in the window) links to it.
// - An outbound call goes to the job of its trace whose execution contains the call's start (the innermost,
// i.e. latest-starting, one), else the trace's endpoint request, else the trace's root job, else external.
// Approximate.
internal static partial class TopologyGraphBuilder
{
    public const string ExternalId = TopologyNodeKinds.External;

    // Below this an observed keep ratio is rounding, not sampling.
    private const double SampledThreshold = 1.01;

    // The executor's Type is stored assembly-qualified; the assembly version in it changes between releases.
    private const string WebhookExecutorTypePrefix = "Warp.Core.Webhooks.ExecuteWebhookDelivery,";

    public static (IReadOnlyList<TopologyNodeModel> Nodes, IReadOnlyList<TopologyEdgeModel> Edges) Build(TopologyGraphInput input) => new Graph(input).Run();

    // Job.Type/HandlerType are assembly-qualified WITH the assembly version (and culture, public key token), so a deploy
    // that bumps the version would split every type into two nodes. Node identity drops those three parts everywhere,
    // generic arguments included: `Shop.Send, Shop, Version=1.2.0.0, Culture=neutral, PublicKeyToken=null` => `Shop.Send, Shop`.
    public static string NormalizeTypeName(string name) => VersionParts().Replace(name, string.Empty);

    public static bool IsWebhookExecutor(string? type) => type is not null && type.StartsWith(WebhookExecutorTypePrefix, StringComparison.Ordinal);

    // A message-routed job is identified by its handler (one message type fans out to several handlers); every
    // other job by its type. Routed = its `ParentJobId` parent is a message.
    public static (string Kind, string FullName) Identity(JobKind kind, string? type, string? handlerType, Guid? parentJobId, Func<Guid, JobKind?> kindOf) => kind switch
    {
        JobKind.Message => (TopologyNodeKinds.Message, NormalizeTypeName(type ?? "Message")),

        // A batch's Type is its free-text NAME (null when unnamed), not a type: kept as is, "" for an unnamed batch.
        JobKind.Batch => (TopologyNodeKinds.Batch, type ?? string.Empty),
        _ when handlerType is not null && parentJobId is { } parent && kindOf(parent) == JobKind.Message => (TopologyNodeKinds.Job, NormalizeTypeName(handlerType)),
        _ => (TopologyNodeKinds.Job, NormalizeTypeName(type ?? "Job")),
    };

    // The type name without namespace, generic arguments or assembly: `Shop.Jobs.SendInvoice, Shop` ⇒ `SendInvoice`.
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
            else if ((c == ',' || c == '`') && depth == 0)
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

    // Nearest-rank percentile of an ascending list; null when empty.
    public static double? Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0)
        {
            return null;
        }

        var rank = (int)Math.Ceiling(p * sorted.Count);

        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }

    // The endpoint identity, in the same form as its counter key (`EndpointCounterKeys.NormalizeRoute`; the row's template is already normalised).
    public static string EndpointName(string method, string routeTemplate) => $"{method.ToUpperInvariant()} {routeTemplate}";

    [GeneratedRegex(@",\s*(?:Version|Culture|PublicKeyToken)=[^,\]]*", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex VersionParts();

    private static double? Rate(long errors, long denominator) => denominator == 0 ? null : (double)errors / denominator;

    private static bool IsWebhookFailure(WebhookDeliveryStatus status) => status is WebhookDeliveryStatus.Exhausted or WebhookDeliveryStatus.Parked;

    private static bool IsWebhookSettled(WebhookDeliveryStatus status) => status is WebhookDeliveryStatus.Delivered or WebhookDeliveryStatus.Exhausted or WebhookDeliveryStatus.Parked;

    private sealed class Graph
    {
        private readonly TopologyGraphInput _input;
        private readonly Dictionary<Guid, TopologyParentRow> _parents;
        private readonly Dictionary<string, NodeAccumulator> _nodes = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Source, string Target, string Kind), EdgeAccumulator> _edges = [];

        public Graph(TopologyGraphInput input)
        {
            _input = input;
            _parents = input.OutsideParents.ToDictionary(x => x.Id);
            foreach (var job in input.Jobs)
            {
                _parents[job.Id] = new TopologyParentRow(job.Id, job.Kind, job.Type, job.HandlerType, job.ParentJobId);
            }
        }

        public (IReadOnlyList<TopologyNodeModel> Nodes, IReadOnlyList<TopologyEdgeModel> Edges) Run()
        {
            // Every webhook executor stays out of the job nodes, also one whose delivery was swept or whose payload did
            // not parse (no run): it is drawn through its webhook node or not at all.
            foreach (var job in _input.Jobs.Where(x => !IsWebhookExecutor(x.Type)))
            {
                var execution = _input.Executions.GetValueOrDefault(job.Id);
                var target = JobNode(job);
                target.Stats.Add(job, execution);
                target.CountApplication(job.Application);
                target.AddJobIdentity(job);

                var (source, kind) = ResolveSource(job);
                source.AddSourceOf(job);
                Edge(source, target, kind, exact: true).Stats.Add(job, execution);
            }

            AddWebhooks();
            AddAdapterCalls();

            foreach (var (name, stats) in _input.EndpointStats)
            {
                Node(TopologyNodeKinds.Endpoint, name).EndpointStats = stats;
            }

            var nodeModels = _nodes.Values
                .OrderBy(x => x.Id, StringComparer.Ordinal)
                .Select(x => x.ToModel())
                .ToList();
            var edgeModels = _edges.Values
                .OrderBy(x => x.Source.Id, StringComparer.Ordinal)
                .ThenBy(x => x.Target.Id, StringComparer.Ordinal)
                .Select(x => x.ToModel())
                .ToList();

            return (nodeModels, edgeModels);
        }

        private JobKind? KindOf(Guid id)
        {
            if (_parents.TryGetValue(id, out var row))
            {
                return row.Kind;
            }

            return _input.AncestorKinds.TryGetValue(id, out var kind) ? kind : null;
        }

        private NodeAccumulator JobNode(TopologyJobRow job)
        {
            var (kind, fullName) = Identity(job.Kind, job.Type, job.HandlerType, job.ParentJobId, KindOf);

            return Node(kind, Spelled(kind, fullName));
        }

        // A batch's name is free text of the job table, not a name counter keys carry.
        private string Spelled(string kind, string fullName)
            => _input.Spellings is null || string.Equals(kind, TopologyNodeKinds.Batch, StringComparison.Ordinal)
                ? fullName
                : _input.Spellings.Of(StoreKeyDimension.JobType, fullName);

        private NodeAccumulator ParentNode(TopologyParentRow parent)
        {
            var (kind, fullName) = Identity(parent.Kind, parent.Type, parent.HandlerType, parent.ParentJobId, KindOf);
            var node = Node(kind, Spelled(kind, fullName));
            node.SetIdentity(parent.Type, parent.HandlerType);

            return node;
        }

        private (NodeAccumulator Source, string EdgeKind) ResolveSource(TopologyJobRow job)
        {
            if (job.ParentJobId is { } parentId)
            {
                if (!_parents.TryGetValue(parentId, out var parent))
                {
                    return (External(), TopologyEdgeKinds.External);
                }

                var edgeKind = parent.Kind switch
                {
                    JobKind.Message => TopologyEdgeKinds.Routed,
                    JobKind.Batch => TopologyEdgeKinds.Batch,
                    _ => TopologyEdgeKinds.Continuation,
                };

                return (ParentNode(parent), edgeKind);
            }

            if (job.SpawnedByJobId is { } spawnedBy)
            {
                return _parents.TryGetValue(spawnedBy, out var publisher)
                    ? (ParentNode(publisher), TopologyEdgeKinds.Published)
                    : (External(), TopologyEdgeKinds.External);
            }

            if (_input.RecurringByJob.TryGetValue(job.Id, out var recurring))
            {
                return (Node(TopologyNodeKinds.Recurring, recurring), TopologyEdgeKinds.Recurring);
            }

            if (job.TraceId is { } traceId && RequestAt(traceId, job.CreateTime) is { } call)
            {
                return (EndpointNode(call), TopologyEdgeKinds.Endpoint);
            }

            return (External(), TopologyEdgeKinds.External);
        }

        // A trace can cross services (A's request calls B's, which publishes the job), so the request that started a
        // job or made a call is the LATEST one of the trace that had started by then (a row is stamped at the end of
        // its request: start = Timestamp - DurationMs). None started before it (clock skew) => the trace's first.
        private TopologyEndpointCall? RequestAt(Guid traceId, DateTime at)
        {
            if (!_input.EndpointCallsByTrace.TryGetValue(traceId, out var calls) || calls.Count == 0)
            {
                return null;
            }

            return calls
                .Where(x => x.Timestamp.AddMilliseconds(-x.DurationMs) <= at)
                .MaxBy(x => x.Timestamp.AddMilliseconds(-x.DurationMs)) ?? calls[0];
        }

        private NodeAccumulator EndpointNode(TopologyEndpointCall call)
        {
            var endpoint = Node(TopologyNodeKinds.Endpoint, EndpointName(call.Method, call.RouteTemplate));
            endpoint.AddEndpointCall(call);

            return endpoint;
        }

        // Retries of one delivery keep the sender of its first run in the window, so a retry staged by a server
        // task (no publishing job) still links to whoever sent the webhook.
        private void AddWebhooks()
        {
            var senders = new Dictionary<Guid, NodeAccumulator>();
            var runs = _input.Jobs
                .Where(x => _input.WebhookRuns.ContainsKey(x.Id))
                .OrderBy(x => x.CreateTime);
            foreach (var job in runs)
            {
                var run = _input.WebhookRuns[job.Id];
                if (!senders.TryGetValue(run.DeliveryId, out var sender))
                {
                    (sender, _) = ResolveSource(job);
                    senders[run.DeliveryId] = sender;
                }

                var execution = _input.Executions.GetValueOrDefault(job.Id);
                var webhook = Node(TopologyNodeKinds.Webhook, run.EventType);
                webhook.Stats.AddRun(job, execution, run);
                webhook.CountApplication(job.Application);
                Edge(sender, webhook, TopologyEdgeKinds.Webhook, exact: true).Stats.AddRun(job, execution, run);
            }

            foreach (var (eventType, statuses) in _input.WebhookStatuses)
            {
                Node(TopologyNodeKinds.Webhook, eventType).WebhookStatuses = statuses;
            }
        }

        private void AddAdapterCalls()
        {
            var intervals = _input.Jobs
                .Where(x => x.TraceId is not null)
                .Where(x => !IsWebhookExecutor(x.Type))
                .Where(x => _input.Executions.ContainsKey(x.Id))
                .GroupBy(x => x.TraceId!.Value)
                .ToDictionary(x => x.Key, x => x.Select(y => (Job: y, Execution: _input.Executions[y.Id])).ToList());
            var roots = _input.Jobs
                .Where(x => x.TraceId is not null)
                .Where(x => x.ParentJobId is null)
                .Where(x => x.SpawnedByJobId is null)
                .Where(x => !IsWebhookExecutor(x.Type))
                .GroupBy(x => x.TraceId!.Value)
                .ToDictionary(x => x.Key, x => x.MinBy(y => y.CreateTime)!);

            foreach (var call in _input.AdapterCalls)
            {
                var source = AttributeCall(call, intervals, roots);
                var target = Node(TopologyNodeKinds.Adapter, $"{call.AdapterName}.{call.Operation}");
                var sampling = _input.AdapterSampling.GetValueOrDefault(call.AdapterName) ?? new TopologySampling(1, SuccessesNotRecorded: false, LowerBound: false);
                if (_input.AdapterRowsTruncated)
                {
                    sampling = sampling with { LowerBound = true };
                }

                target.Sampling = sampling;
                target.AdapterName = call.AdapterName;
                target.Stats.AddCall(call.Outcome, call.DurationMs);
                target.CountApplication(call.Application);

                var edge = Edge(source, target, TopologyEdgeKinds.Call, exact: false);
                edge.Sampling = sampling;
                edge.Stats.AddCall(call.Outcome, call.DurationMs);
            }
        }

        private NodeAccumulator AttributeCall(
            TopologyAdapterCall call,
            Dictionary<Guid, List<(TopologyJobRow Job, TopologyExecution Execution)>> intervals,
            Dictionary<Guid, TopologyJobRow> roots)
        {
            if (!Guid.TryParseExact(call.TraceId, "N", out var traceId))
            {
                return External();
            }

            if (intervals.TryGetValue(traceId, out var running))
            {
                var innermost = running
                    .Where(x => x.Execution.Timestamp.AddMilliseconds(-x.Execution.DurationMs) <= call.Timestamp)
                    .Where(x => x.Execution.Timestamp >= call.Timestamp)
                    .MaxBy(x => x.Execution.Timestamp.AddMilliseconds(-x.Execution.DurationMs));
                if (innermost.Job is not null)
                {
                    return JobNode(innermost.Job);
                }
            }

            if (RequestAt(traceId, call.Timestamp) is { } request)
            {
                return EndpointNode(request);
            }

            return roots.TryGetValue(traceId, out var root) ? JobNode(root) : External();
        }

        private NodeAccumulator External() => Node(TopologyNodeKinds.External, ExternalId);

        private NodeAccumulator Node(string kind, string fullName)
        {
            var id = string.Equals(kind, TopologyNodeKinds.External, StringComparison.Ordinal) ? ExternalId : $"{kind}:{fullName}";
            if (!_nodes.TryGetValue(id, out var node))
            {
                node = new NodeAccumulator(id, kind, fullName);
                _nodes[id] = node;
            }

            return node;
        }

        private EdgeAccumulator Edge(NodeAccumulator source, NodeAccumulator target, string kind, bool exact)
        {
            // Keyed by kind too: a type that both publishes another and is continued by it gets two edges, each of
            // which opens exactly its own jobs.
            if (!_edges.TryGetValue((source.Id, target.Id, kind), out var edge))
            {
                edge = new EdgeAccumulator(source, target, kind, exact);
                _edges[(source.Id, target.Id, kind)] = edge;
            }

            return edge;
        }
    }

    private sealed class Stats
    {
        private readonly List<double> _durations = [];
        private readonly List<double> _queueWaits = [];
        private readonly Dictionary<Guid, WebhookDeliveryStatus> _deliveries = [];

        public long Count { get; private set; }

        public long Errors { get; private set; }

        public long Executed { get; private set; }

        public long InFlight { get; private set; }

        public long Successes { get; private set; }

        public long Attempts { get; private set; }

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

            AddExecution(job, execution);
        }

        public void AddCall(AdapterCallOutcome outcome, double durationMs)
        {
            Count++;
            Executed++;
            if (outcome == AdapterCallOutcome.Success)
            {
                Successes++;
            }
            else
            {
                Errors++;
            }

            _durations.Add(durationMs);
        }

        // A webhook is counted in deliveries (its status is the delivery's), timed per run (attempt).
        public void AddRun(TopologyJobRow job, TopologyExecution? execution, TopologyWebhookRun run)
        {
            Attempts++;
            _deliveries[run.DeliveryId] = run.Status;
            Count = _deliveries.Count;
            Errors = _deliveries.Values.Count(IsWebhookFailure);
            Executed = _deliveries.Values.Count(IsWebhookSettled);
            InFlight = _deliveries.Values.Count(x => x == WebhookDeliveryStatus.Pending);
            AddExecution(job, execution);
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

        // Failures are never sampled, so only successes scale.
        public long ScaledCount(TopologySampling? sampling) => sampling is null || sampling.Scale <= SampledThreshold
            ? Count
            : Count - Successes + (long)Math.Round(Successes * sampling.Scale);

        private void AddExecution(TopologyJobRow job, TopologyExecution? execution)
        {
            if (execution is null)
            {
                return;
            }

            _durations.Add(execution.DurationMs);

            // ScheduleTime is reset on requeue, so this is the last attempt's wait, like the qwait counters.
            var start = execution.Timestamp.AddMilliseconds(-execution.DurationMs);
            _queueWaits.Add(Math.Max(0, (start - job.ScheduleTime).TotalMilliseconds));
        }
    }

    private sealed class NodeAccumulator(string id, string kind, string fullName)
    {
        private readonly Dictionary<string, int> _applications = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> _endpointCalls = [];
        private readonly SortedSet<string> _queues = new(StringComparer.Ordinal);
        private string? _identifiedBy;

        public string Id { get; } = id;

        public string Kind { get; } = kind;

        public Stats Stats { get; } = new();

        public TopologyEndpointStats? EndpointStats { get; set; }

        public string? AdapterName { get; set; }

        public TopologySampling? Sampling { get; set; }

        public IReadOnlyDictionary<WebhookDeliveryStatus, long>? WebhookStatuses { get; set; }

        // A recurring or external node has no row of its own: it is described by the jobs it started.
        public void AddSourceOf(TopologyJobRow job)
        {
            if (string.Equals(Kind, TopologyNodeKinds.Recurring, StringComparison.Ordinal) || string.Equals(Kind, TopologyNodeKinds.External, StringComparison.Ordinal))
            {
                Stats.Add(job, execution: null);
            }
        }

        public void AddEndpointCall(TopologyEndpointCall call)
        {
            if (_endpointCalls.Add(call.Id))
            {
                Stats.AddCall(call.Outcome, call.DurationMs);
                CountApplication(call.Application);
            }
        }

        // A job node is a job type, or (for a message-routed job) a handler: the job list filters on one or the other.
        public void AddJobIdentity(TopologyJobRow job)
        {
            if (!string.Equals(Kind, TopologyNodeKinds.Job, StringComparison.Ordinal))
            {
                return;
            }

            _queues.Add(job.Queue);
            SetIdentity(job.Type, job.HandlerType);
        }

        public void SetIdentity(string? type, string? handlerType)
        {
            if (string.Equals(Kind, TopologyNodeKinds.Job, StringComparison.Ordinal))
            {
                _identifiedBy ??= handlerType is not null && string.Equals(fullName, handlerType, StringComparison.Ordinal) && !string.Equals(fullName, type, StringComparison.Ordinal)
                    ? "handler"
                    : "type";
            }
        }

        public void CountApplication(string? application)
        {
            if (application is not null)
            {
                _applications[application] = _applications.GetValueOrDefault(application) + 1;
            }
        }

        public TopologyNodeModel ToModel()
        {
            Stats.Seal();
            var isTypeName = Kind is TopologyNodeKinds.Job or TopologyNodeKinds.Message;
            var (count, errors, executed, inFlight) = Totals();
            var sampling = Sampling ?? EndpointStats?.Sampling;
            var name = isTypeName ? ShortName(fullName) : fullName;
            if (string.Equals(Kind, TopologyNodeKinds.Batch, StringComparison.Ordinal) && fullName.Length == 0)
            {
                name = "Unnamed batch";
            }

            return new TopologyNodeModel
            {
                Id = Id,
                Kind = Kind,
                Name = name,
                FullName = fullName,
                Application = EndpointStats?.Application ?? (_applications.Count == 0 ? null : _applications.MaxBy(x => x.Value).Key),
                Adapter = AdapterName,
                IdentifiedBy = _identifiedBy ?? (string.Equals(Kind, TopologyNodeKinds.Job, StringComparison.Ordinal) ? "type" : null),
                Queues = [.. _queues],
                Count = count,
                Errors = errors,
                ErrorRate = Rate(errors, executed),
                Finished = executed,
                P50Ms = Stats.P50,
                P95Ms = Stats.P95,
                InFlight = inFlight,
                StatsSource = TopologyStatsSources.Rows,
                Estimated = sampling is { Scale: > SampledThreshold },
                LowerBound = sampling?.LowerBound == true,
                SuccessesNotRecorded = sampling?.SuccessesNotRecorded == true,
                Attempts = string.Equals(Kind, TopologyNodeKinds.Webhook, StringComparison.Ordinal) ? Stats.Attempts : null,
                Statuses = WebhookStatuses?.ToDictionary(x => x.Key.ToString(), x => x.Value, StringComparer.Ordinal),
            };
        }

        // An endpoint is its WINDOW rows, successes scaled by the route's keep ratio (failures are always kept); a
        // webhook's deliveries created in the window are read from the delivery rows (a delivery whose runs all fall
        // outside the window still counts).
        private (long Count, long Errors, long Executed, long InFlight) Totals()
        {
            if (EndpointStats is { } stats)
            {
                var scale = stats.Sampling.Scale > SampledThreshold ? stats.Sampling.Scale : 1;
                var calls = stats.Failures + (long)Math.Round(stats.Successes * scale);

                return (calls, stats.Failures, calls, 0);
            }

            if (WebhookStatuses is { } statuses)
            {
                return (
                    statuses.Values.Sum(),
                    statuses.Where(x => IsWebhookFailure(x.Key)).Sum(x => x.Value),
                    statuses.Where(x => IsWebhookSettled(x.Key)).Sum(x => x.Value),
                    statuses.GetValueOrDefault(WebhookDeliveryStatus.Pending));
            }

            return (Stats.ScaledCount(Sampling), Stats.Errors, Stats.Executed - Stats.Count + Stats.ScaledCount(Sampling), Stats.InFlight);
        }
    }

    private sealed class EdgeAccumulator(NodeAccumulator source, NodeAccumulator target, string kind, bool exact)
    {
        public NodeAccumulator Source { get; } = source;

        public NodeAccumulator Target { get; } = target;

        public Stats Stats { get; } = new();

        public TopologySampling? Sampling { get; set; }

        public TopologyEdgeModel ToModel()
        {
            Stats.Seal();
            var count = Stats.ScaledCount(Sampling);

            // An endpoint whose rows are sampled (or trimmed) misses the jobs of every request it did not keep: those
            // land on external. The count it shows is what was linked, so a lower bound, not an estimate.
            var sourceRowsIncomplete = Source.EndpointStats?.Sampling is { } sampled
                && (sampled.Scale > SampledThreshold || sampled.LowerBound || sampled.SuccessesNotRecorded);

            return new TopologyEdgeModel
            {
                Source = Source.Id,
                Target = Target.Id,
                Kind = kind,
                Count = count,
                Errors = Stats.Errors,
                ErrorRate = Rate(Stats.Errors, Stats.Executed - Stats.Count + count),
                Finished = Stats.Executed - Stats.Count + count,
                P50Ms = Stats.P50,
                P95Ms = Stats.P95,
                QueueWaitP50Ms = Stats.QueueWaitP50,
                QueueWaitP95Ms = Stats.QueueWaitP95,
                InFlight = Stats.InFlight,
                Exact = exact,
                Estimated = Sampling is { Scale: > SampledThreshold },
                LowerBound = Sampling?.LowerBound == true || sourceRowsIncomplete,
                Attempts = string.Equals(kind, TopologyEdgeKinds.Webhook, StringComparison.Ordinal) ? Stats.Attempts : null,
            };
        }
    }
}
