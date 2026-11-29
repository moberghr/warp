using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>The badge inputs, each one cheap read (§8.35).</summary>
internal sealed class TopologyBadgeData
{
    public IReadOnlyList<(SloKind Kind, string Dimension, string? Application, SloState State)> Slos { get; init; } = [];

    /// <summary>Circuit-breaker group keys that are not closed.</summary>
    public IReadOnlySet<string> OpenBreakers { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Unresolved error groups per (source, culprit).</summary>
    public IReadOnlyDictionary<(ErrorSource Source, string Culprit), long> Issues { get; init; } = new Dictionary<(ErrorSource Source, string Culprit), long>();

    /// <summary>Last sampled backlog depth per queue.</summary>
    public IReadOnlyDictionary<string, long> Backlog { get; init; } = new Dictionary<string, long>(StringComparer.Ordinal);
}

/// <summary>
/// Pure steps after the graph is built (§8.35). <see cref="Enrich"/> runs once per window and is cached with it
/// (lanes from the executing application, the per-lane external entry, badges); <see cref="View"/> runs per request
/// (the application filter, the node cap, the comparison with the previous window).
/// </summary>
internal static class TopologyPostProcess
{
    public const int MaxNodes = 200;

    public const string OtherName = "{other}";

    private static readonly SloKind[] TypeScopedSlos = [SloKind.SuccessRate, SloKind.ExecutionLatency, SloKind.DeadlineAttainment];
    private static readonly SloKind[] QueueScopedSlos = [SloKind.QueueWaitLatency, SloKind.BacklogDepth];

    public static TopologyModel Enrich(
        TopologyModel graph,
        IReadOnlyDictionary<(string Dimension, string Id), IReadOnlyDictionary<string, long>> executors,
        TopologyBadgeData badges)
    {
        var nodes = graph.Nodes
            .Select(x => WithExecutor(x, executors))
            .ToList();
        var byId = nodes.ToDictionary(x => x.Id, StringComparer.Ordinal);

        // A recurring schedule has no row of its own: it sits in the lane that runs what it fires.
        nodes = nodes.ConvertAll(x => string.Equals(x.Kind, TopologyNodeKinds.Recurring, StringComparison.Ordinal)
            ? x with { Application = MainApplication(graph.Edges.Where(y => string.Equals(y.Source, x.Id, StringComparison.Ordinal)), byId) }
            : x);
        byId = nodes.ToDictionary(x => x.Id, StringComparer.Ordinal);

        var (withExternals, edges) = SplitExternal(nodes, graph.Edges, byId);
        var badged = withExternals
            .Select(x => x with { Badges = Badges(x, badges) })
            .OrderBy(x => x.Id, StringComparer.Ordinal)
            .ToList();
        var applications = badged
            .SelectMany(x => x.OtherApplications.Prepend(x.Application))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        return graph with
        {
            Nodes = badged,
            Edges = edges,
            Applications = applications,
        };
    }

    public static TopologyModel View(TopologyModel graph, TopologyModel? previous, string? application, int maxNodes = MaxNodes)
    {
        var (nodes, edges) = Filter(graph.Nodes, graph.Edges, application);
        var (folded, foldedEdges, foldedCount) = Fold(nodes, edges, maxNodes);

        TopologyCompareModel? compare = null;
        if (previous is not null)
        {
            var (previousNodes, previousEdges) = Filter(previous.Nodes, previous.Edges, application);
            compare = new TopologyCompareModel
            {
                From = previous.From,
                To = previous.To,
                Truncated = previous.Truncated,
                Nodes = previousNodes.ToDictionary(x => x.Id, x => new TopologySnapshotModel(x.Count, x.ErrorRate, x.P95Ms), StringComparer.Ordinal),
                Edges = previousEdges.ToDictionary(EdgeKey, x => new TopologySnapshotModel(x.Count, x.ErrorRate, x.P95Ms), StringComparer.Ordinal),
            };
        }

        return graph with
        {
            Application = string.IsNullOrEmpty(application) ? null : application,
            Nodes = folded,
            Edges = foldedEdges,
            FoldedNodes = foldedCount,
            Compare = compare,
        };
    }

    public static string EdgeKey(TopologyEdgeModel edge) => $"{edge.Source}->{edge.Target}";

    /// <summary>
    /// The application's lane plus every node one edge away, so a cross-application edge stays visible. Not a row
    /// filter on <c>Job.Application</c>, which is the publisher (§8.23).
    /// </summary>
    public static (List<TopologyNodeModel> Nodes, List<TopologyEdgeModel> Edges) Filter(IReadOnlyList<TopologyNodeModel> nodes, IReadOnlyList<TopologyEdgeModel> edges, string? application)
    {
        if (string.IsNullOrEmpty(application))
        {
            return ([.. nodes], [.. edges]);
        }

        var lane = nodes
            .Where(x => string.Equals(x.Application, application, StringComparison.Ordinal))
            .Select(x => x.Id)
            .ToHashSet(StringComparer.Ordinal);
        var keptEdges = edges
            .Where(x => lane.Contains(x.Source) || lane.Contains(x.Target))
            .ToList();
        var kept = keptEdges
            .SelectMany(x => new[] { x.Source, x.Target })
            .Concat(lane)
            .ToHashSet(StringComparer.Ordinal);

        return ([.. nodes.Where(x => kept.Contains(x.Id))], keptEdges);
    }

    /// <summary>
    /// Folds the lowest-traffic job nodes of each lane into one <c>{other}</c> node per lane until the graph has at most
    /// <paramref name="maxNodes"/> nodes. A folded node's percentiles are dropped (they cannot be merged).
    /// </summary>
    public static (List<TopologyNodeModel> Nodes, List<TopologyEdgeModel> Edges, int Folded) Fold(List<TopologyNodeModel> nodes, List<TopologyEdgeModel> edges, int maxNodes)
    {
        if (nodes.Count <= maxNodes)
        {
            return (nodes, edges, 0);
        }

        var candidates = nodes
            .Where(x => string.Equals(x.Kind, TopologyNodeKinds.Job, StringComparison.Ordinal))
            .OrderBy(x => x.Count)
            .ThenBy(x => x.Id, StringComparer.Ordinal)
            .ToList();
        var foldInto = new Dictionary<string, string>(StringComparer.Ordinal);
        var otherNodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in candidates)
        {
            if (nodes.Count - foldInto.Count + otherNodes.Count <= maxNodes)
            {
                break;
            }

            var other = $"{TopologyNodeKinds.Job}:{OtherName}:{node.Application}";
            foldInto[node.Id] = other;
            otherNodes.Add(other);
        }

        var keptNodes = nodes
            .Where(x => !foldInto.ContainsKey(x.Id))
            .ToList();
        var others = nodes
            .Where(x => foldInto.ContainsKey(x.Id))
            .GroupBy(x => foldInto[x.Id], StringComparer.Ordinal)
            .Select(x =>
                new TopologyNodeModel
                {
                    Id = x.Key,
                    Kind = TopologyNodeKinds.Job,
                    Name = $"{OtherName} ({x.Count()})",
                    FullName = OtherName,
                    Application = x.First().Application,
                    Count = x.Sum(y => y.Count),
                    Errors = x.Sum(y => y.Errors),
                    InFlight = x.Sum(y => y.InFlight),
                    ErrorRate = Rate(x.Sum(y => y.Errors), x.Sum(y => y.Count - y.InFlight)),
                });

        string Map(string id) => foldInto.GetValueOrDefault(id) ?? id;
        var mergedEdges = edges
            .GroupBy(x => (Source: Map(x.Source), Target: Map(x.Target)))
            .Select(x => x.Count() == 1 && !foldInto.ContainsKey(x.First().Source) && !foldInto.ContainsKey(x.First().Target)
                ? x.First()
                : MergeEdges(x.Key.Source, x.Key.Target, [.. x]))
            .ToList();

        return ([.. keptNodes, .. others], mergedEdges, foldInto.Count);
    }

    private static double? Rate(long errors, long denominator) => denominator <= 0 ? null : (double)errors / denominator;

    private static TopologyEdgeModel MergeEdges(string source, string target, List<TopologyEdgeModel> edges)
    {
        var count = edges.Sum(x => x.Count);
        var errors = edges.Sum(x => x.Errors);
        var inFlight = edges.Sum(x => x.InFlight);

        return new TopologyEdgeModel
        {
            Source = source,
            Target = target,
            Kind = edges[0].Kind,
            Count = count,
            Errors = errors,
            InFlight = inFlight,
            ErrorRate = Rate(errors, count - inFlight),
            Exact = edges.TrueForAll(x => x.Exact),
            Estimated = edges.Exists(x => x.Estimated),
            LowerBound = edges.Exists(x => x.LowerBound),
            Attempts = edges.Exists(x => x.Attempts is not null) ? edges.Sum(x => x.Attempts ?? 0) : null,
        };
    }

    // A job/handler node sits in the lane of the application that executes it (jobstat-app, which survives job
    // cleanup); the others that also run it are listed. Messages, batches, endpoints, adapters keep their row's
    // application (publisher, owner, caller).
    private static TopologyNodeModel WithExecutor(TopologyNodeModel node, IReadOnlyDictionary<(string Dimension, string Id), IReadOnlyDictionary<string, long>> executors)
    {
        if (!string.Equals(node.Kind, TopologyNodeKinds.Job, StringComparison.Ordinal))
        {
            return node;
        }

        var dimension = string.Equals(node.IdentifiedBy, "handler", StringComparison.Ordinal) ? JobStatsKeys.HandlerMarker : JobStatsKeys.TypeMarker;
        if (!executors.TryGetValue((dimension, JobStatsKeys.Sanitize(node.FullName)), out var applications) || applications.Count == 0)
        {
            return node;
        }

        var ordered = applications
            .OrderByDescending(x => x.Value)
            .ThenBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => x.Key)
            .ToList();

        return node with { Application = ordered[0], OtherApplications = [.. ordered.Skip(1)] };
    }

    private static string? MainApplication(IEnumerable<TopologyEdgeModel> outgoing, Dictionary<string, TopologyNodeModel> byId) => outgoing
        .Select(x => (Application: byId.GetValueOrDefault(x.Target)?.Application, x.Count))
        .Where(x => x.Application is not null)
        .GroupBy(x => x.Application!, StringComparer.Ordinal)
        .OrderByDescending(x => x.Sum(y => y.Count))
        .ThenBy(x => x.Key, StringComparer.Ordinal)
        .Select(x => x.Key)
        .FirstOrDefault();

    // One external entry per lane: a root job with no known source enters the lane that runs it.
    private static (List<TopologyNodeModel> Nodes, List<TopologyEdgeModel> Edges) SplitExternal(List<TopologyNodeModel> nodes, IReadOnlyList<TopologyEdgeModel> edges, Dictionary<string, TopologyNodeModel> byId)
    {
        if (!byId.ContainsKey(TopologyGraphBuilder.ExternalId))
        {
            return (nodes, [.. edges]);
        }

        string? LaneOf(TopologyEdgeModel edge) => byId.GetValueOrDefault(edge.Target)?.Application;
        string ExternalFor(string? application) => application is null ? TopologyGraphBuilder.ExternalId : $"{TopologyGraphBuilder.ExternalId}:{application}";

        var rewritten = edges
            .Select(x => string.Equals(x.Source, TopologyGraphBuilder.ExternalId, StringComparison.Ordinal) ? x with { Source = ExternalFor(LaneOf(x)) } : x)
            .ToList();
        var externals = rewritten
            .Where(x => x.Source.StartsWith(TopologyGraphBuilder.ExternalId, StringComparison.Ordinal))
            .GroupBy(x => x.Source, StringComparer.Ordinal)
            .Select(x =>
            {
                var count = x.Sum(y => y.Count);
                var errors = x.Sum(y => y.Errors);
                var inFlight = x.Sum(y => y.InFlight);

                return new TopologyNodeModel
                {
                    Id = x.Key,
                    Kind = TopologyNodeKinds.External,
                    Name = TopologyNodeKinds.External,
                    FullName = TopologyNodeKinds.External,
                    Application = LaneOf(x.First()),
                    Count = count,
                    Errors = errors,
                    InFlight = inFlight,
                    ErrorRate = Rate(errors, count - inFlight),
                };
            });

        return ([.. nodes.Where(x => !string.Equals(x.Id, TopologyGraphBuilder.ExternalId, StringComparison.Ordinal)), .. externals], rewritten);
    }

    private static TopologyBadgesModel? Badges(TopologyNodeModel node, TopologyBadgeData data)
    {
        var isJobType = string.Equals(node.Kind, TopologyNodeKinds.Job, StringComparison.Ordinal) && string.Equals(node.IdentifiedBy, "type", StringComparison.Ordinal);
        var isJob = string.Equals(node.Kind, TopologyNodeKinds.Job, StringComparison.Ordinal);
        var isMessage = string.Equals(node.Kind, TopologyNodeKinds.Message, StringComparison.Ordinal);

        var slo = (isJob || isMessage) ? WorstSlo(node, data, isJobType || isMessage) : null;
        var circuitOpen = isJob && data.OpenBreakers.Contains(TopologyGraphBuilder.ShortName(node.FullName));
        var issues = node.Kind switch
        {
            // A job's culprit is its Type without the assembly; a routed handler's errors carry the MESSAGE type, so
            // they cannot be told apart per handler and get no badge.
            TopologyNodeKinds.Job when isJobType => data.Issues.GetValueOrDefault((ErrorSource.Job, WarpTelemetry.GetShortTypeName(node.FullName))),
            TopologyNodeKinds.Endpoint => data.Issues.Where(x => x.Key.Source == ErrorSource.Endpoint && string.Equals(x.Key.Culprit, node.FullName, StringComparison.OrdinalIgnoreCase)).Sum(x => x.Value),
            TopologyNodeKinds.Adapter => data.Issues.GetValueOrDefault((ErrorSource.Adapter, node.FullName)),
            _ => 0,
        };
        long? backlog = isJob && node.Queues.Count > 0
            ? node.Queues.Sum(x => data.Backlog.GetValueOrDefault(x))
            : null;

        if (slo is null && !circuitOpen && issues == 0 && backlog is null)
        {
            return null;
        }

        return new TopologyBadgesModel { Slo = slo, CircuitOpen = circuitOpen, OpenIssues = issues, Backlog = backlog };
    }

    // Type-scoped objectives name the job's Type (the jobstat id); queue-scoped ones a queue the node's jobs ran on.
    private static string? WorstSlo(TopologyNodeModel node, TopologyBadgeData data, bool typeScoped)
    {
        var sanitized = JobStatsKeys.Sanitize(node.FullName);
        var matching = data.Slos
            .Where(x => x.Application is null || string.Equals(x.Application, node.Application, StringComparison.Ordinal))
            .Where(x => (typeScoped && TypeScopedSlos.Contains(x.Kind) && string.Equals(x.Dimension, sanitized, StringComparison.Ordinal))
                || (QueueScopedSlos.Contains(x.Kind) && node.Queues.Contains(x.Dimension, StringComparer.Ordinal)))
            .Select(x => x.State)
            .ToList();

        return matching.Count == 0 ? null : matching.MaxBy(Severity).ToString();
    }

    private static int Severity(SloState state) => state switch
    {
        SloState.Breaching => 4,
        SloState.Warning => 3,
        SloState.Acknowledged => 2,
        SloState.NoData => 1,
        _ => 0,
    };
}
