using Warp.Core.Models;
using Warp.Core.Services;

namespace Warp.Core.Bridging;

// Broker queues and topics on the topology (#441, §8.35), from this process's registrations plus, for listeners, the
// job types servers recorded (BridgeListenerStats.JobType), so a dashboard-only process draws the queues its servers
// receive from. A send job type gets an edge to its target; a listener's queue gets an edge to each job type its
// mapper produces. Drawn only beside job nodes the window has, so the graph keeps showing what happened.
internal static class BridgeTopology
{
    public static TopologyModel Add(
        TopologyModel graph,
        IReadOnlyCollection<BridgeSendEndpoint> sends,
        IReadOnlyCollection<BridgeListenerRegistration> listeners,
        IReadOnlyCollection<BridgeListenerJobType>? recorded = null,
        IEqualityComparer<string>? keyComparer = null)
    {
        var received = listeners
            .SelectMany(BridgeListenerJobType.Of)
            .Concat(recorded ?? [])
            .Distinct()
            .ToList();
        if (sends.Count == 0 && received.Count == 0)
        {
            return graph;
        }

        var jobs = graph.Nodes
            .Where(x => string.Equals(x.Kind, TopologyNodeKinds.Job, StringComparison.Ordinal))
            .ToDictionary(x => x.Id, StringComparer.Ordinal);

        // A recorded job type keeps the spelling its row was first written with, which need not be the node's.
        var jobsByKey = new Dictionary<string, TopologyNodeModel>(keyComparer ?? StringComparer.Ordinal);
        foreach (var node in jobs.Values)
        {
            jobsByKey.TryAdd(node.Id, node);
        }

        var brokers = new Dictionary<string, TopologyNodeModel>(StringComparer.Ordinal);
        var edges = new List<TopologyEdgeModel>();

        foreach (var send in sends)
        {
            if (!jobs.TryGetValue(JobNodeId(send.JobType), out var job))
            {
                continue;
            }

            var broker = Broker(brokers, TopologyNodeKinds.BrokerTarget, send.Kind, send.Address, send.Name, job.Application);

            // Every job of a sent type is a send (a sent type has no local handler), so the job's numbers are the edge's.
            edges.Add(new TopologyEdgeModel
            {
                Source = job.Id,
                Target = broker.Id,
                Kind = TopologyEdgeKinds.Sent,
                Count = job.Count,
                Errors = job.Errors,
                ErrorRate = job.ErrorRate,
                Finished = job.Finished,
                P50Ms = job.P50Ms,
                P95Ms = job.P95Ms,
                InFlight = job.InFlight,
            });
        }

        foreach (var listener in received)
        {
            var jobId = $"{TopologyNodeKinds.Job}:{listener.JobType}";
            if (!jobs.TryGetValue(jobId, out var job) && !jobsByKey.TryGetValue(jobId, out job))
            {
                continue;
            }

            var broker = Broker(brokers, TopologyNodeKinds.BrokerSource, listener.Kind, listener.Address, listener.Listener, job.Application);

            // Two listeners on one queue producing one type are one entry: the edge carries the job's numbers once.
            if (edges.Any(x => string.Equals(x.Source, broker.Id, StringComparison.Ordinal) && string.Equals(x.Target, job.Id, StringComparison.Ordinal)))
            {
                continue;
            }

            // Jobs of a received type may also be published locally: the row link is not there, so not exact.
            edges.Add(new TopologyEdgeModel
            {
                Source = broker.Id,
                Target = job.Id,
                Kind = TopologyEdgeKinds.Received,
                Count = job.Count,
                Errors = job.Errors,
                ErrorRate = job.ErrorRate,
                Finished = job.Finished,
                P50Ms = job.P50Ms,
                P95Ms = job.P95Ms,
                InFlight = job.InFlight,
                Exact = false,
            });
        }

        if (edges.Count == 0)
        {
            return graph;
        }

        return graph with
        {
            Nodes = [.. graph.Nodes, .. brokers.Values.Select(x => x with { Count = edges.Where(y => string.Equals(y.Source, x.Id, StringComparison.Ordinal) || string.Equals(y.Target, x.Id, StringComparison.Ordinal)).Sum(y => y.Count) })],
            Edges = [.. graph.Edges, .. edges],
        };
    }

    public static string NodeId(string nodeKind, string brokerKind, string address) => $"{nodeKind}:{brokerKind}:{address}";

    private static string JobNodeId(Type jobType) => $"{TopologyNodeKinds.Job}:{BridgeListenerJobType.NameOf(jobType)}";

    // A queue both sent to and received from is two nodes: an entry on the left, a destination on the right.
    private static TopologyNodeModel Broker(Dictionary<string, TopologyNodeModel> brokers, string nodeKind, string kind, string address, string name, string? application)
    {
        var id = NodeId(nodeKind, kind, address);
        if (!brokers.TryGetValue(id, out var node))
        {
            node = new TopologyNodeModel
            {
                Id = id,
                Kind = nodeKind,
                Name = name,
                FullName = address,
                Adapter = kind,
                QueueId = BridgeQueueKeys.QueueId(kind, address),
                Application = application,
            };
            brokers[id] = node;
        }

        return node;
    }
}
