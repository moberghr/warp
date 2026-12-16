using Shouldly;
using Warp.Core.Bridging;
using Warp.Core.Data;
using Warp.Core.Models;
using Warp.Core.Services;

namespace Warp.Tests.Bridging;

[Trait("Category", "NoDb")]
public class BridgeTopologyTests
{
    private const string Queue = "https://queue.example/000000000000/orders";

    [TimedFact]
    public void Add_SentTypeInTheWindow_DrawsTheTargetWithTheJobsNumbers()
    {
        var job = JobNode<BridgeOutboundCommand>(count: 40, errors: 2);
        var graph = new TopologyModel { Nodes = [job] };

        var result = BridgeTopology.Add(graph, [new BridgeSendEndpoint(typeof(BridgeOutboundCommand), "sqs", Queue, "orders")], []);

        var broker = result.Nodes.Single(x => string.Equals(x.Kind, TopologyNodeKinds.BrokerTarget, StringComparison.Ordinal));
        broker.Id.ShouldBe(BridgeTopology.NodeId(TopologyNodeKinds.BrokerTarget, "sqs", Queue));
        broker.Name.ShouldBe("orders");
        broker.Adapter.ShouldBe("sqs");
        broker.QueueId.ShouldBe(BridgeQueueKeys.QueueId("sqs", Queue));
        broker.Count.ShouldBe(40);
        var edge = result.Edges.ShouldHaveSingleItem();
        (edge.Source, edge.Target, edge.Kind, edge.Count, edge.Errors, edge.Exact).ShouldBe((job.Id, broker.Id, TopologyEdgeKinds.Sent, 40L, 2L, true));
    }

    [TimedFact]
    public void Add_ListenerQueue_DrawsAnInexactEdgeToEachMappedTypeInTheWindow()
    {
        var job = JobNode<BridgePurchaseEvent>(count: 5, errors: 0);
        var graph = new TopologyModel { Nodes = [job] };
        var listener = new BridgeListenerRegistration("sqs:orders", "sqs", Queue, "in", [typeof(BridgePurchaseEvent), typeof(BridgeOutboundCommand)]);

        var result = BridgeTopology.Add(graph, [], [listener]);

        var edge = result.Edges.ShouldHaveSingleItem();
        edge.Source.ShouldBe(BridgeTopology.NodeId(TopologyNodeKinds.BrokerSource, "sqs", Queue));
        edge.Target.ShouldBe(job.Id);
        edge.Kind.ShouldBe(TopologyEdgeKinds.Received);
        edge.Exact.ShouldBeFalse();
        result.Nodes.Count.ShouldBe(2);
    }

    [TimedFact]
    public void Add_RecordedJobTypeSpelledDifferently_DrawsTheEdgeWhereTheDatabaseEquatesThem()
    {
        var job = JobNode<BridgePurchaseEvent>(count: 3, errors: 0);
        var graph = new TopologyModel { Nodes = [job] };
        var recorded = new BridgeListenerJobType("sqs:orders", "sqs", Queue, BridgeListenerJobType.NameOf(typeof(BridgePurchaseEvent)).ToUpperInvariant());

        BridgeTopology.Add(graph, [], [], [recorded], StoreKeyComparer.IgnoreCaseAndTrailingSpaces).Edges.ShouldHaveSingleItem().Target.ShouldBe(job.Id);
        BridgeTopology.Add(graph, [], [], [recorded], StringComparer.Ordinal).Edges.ShouldBeEmpty();
    }

    [TimedFact]
    public void Add_ListenerRecordedByAnotherProcess_DrawsTheReceiveEdge()
    {
        var job = JobNode<BridgePurchaseEvent>(count: 3, errors: 0);
        var graph = new TopologyModel { Nodes = [job] };
        var recorded = new BridgeListenerJobType("sqs:orders", "sqs", Queue, BridgeListenerJobType.NameOf(typeof(BridgePurchaseEvent)));

        var result = BridgeTopology.Add(graph, [], [], [recorded]);

        var edge = result.Edges.ShouldHaveSingleItem();
        (edge.Source, edge.Target, edge.Kind, edge.Count).ShouldBe((BridgeTopology.NodeId(TopologyNodeKinds.BrokerSource, "sqs", Queue), job.Id, TopologyEdgeKinds.Received, 3L));
        result.Nodes.Single(x => string.Equals(x.Kind, TopologyNodeKinds.BrokerSource, StringComparison.Ordinal)).Name.ShouldBe("sqs:orders");
    }

    [TimedFact]
    public void Add_ListenerBothRegisteredAndRecorded_DrawsOneEdge()
    {
        var job = JobNode<BridgePurchaseEvent>(count: 3, errors: 0);
        var graph = new TopologyModel { Nodes = [job] };
        var listener = new BridgeListenerRegistration("sqs:orders", "sqs", Queue, null, [typeof(BridgePurchaseEvent)]);

        var result = BridgeTopology.Add(graph, [], [listener], [.. BridgeListenerJobType.Of(listener)]);

        result.Edges.ShouldHaveSingleItem().Count.ShouldBe(3);
        result.Nodes.Count.ShouldBe(2);
    }

    [TimedFact]
    public void Add_TwoListenersOnOneQueueAndType_DrawOneQueueAndOneEdge()
    {
        var job = JobNode<BridgePurchaseEvent>(count: 3, errors: 0);
        var graph = new TopologyModel { Nodes = [job] };
        var first = new BridgeListenerRegistration("sqs:orders-a", "sqs", Queue, null, [typeof(BridgePurchaseEvent)]);
        var second = new BridgeListenerRegistration("sqs:orders-b", "sqs", Queue, null, [typeof(BridgePurchaseEvent)]);

        var result = BridgeTopology.Add(graph, [], [first, second], []);

        result.Edges.ShouldHaveSingleItem().Count.ShouldBe(job.Count);
        result.Nodes.Count(x => string.Equals(x.Kind, TopologyNodeKinds.BrokerSource, StringComparison.Ordinal)).ShouldBe(1);
    }

    [TimedFact]
    public void ParseJobType_RoundTripsAddressesAndTypesWithColons()
    {
        var listener = new BridgeListenerRegistration("sqs:orders", "sqs", Queue, null, []);
        var jobType = BridgeListenerJobType.NameOf(typeof(BridgePurchaseEvent));

        var parsed = BridgeListenerStats.ParseJobType(BridgeListenerStats.JobType(listener, jobType));

        parsed.ShouldBe(new BridgeListenerJobType("sqs:orders", "sqs", Queue, jobType));
    }

    [TimedFact]
    public void Add_SendAndListenOnOneQueue_DrawsAnEntryAndADestination()
    {
        var sent = JobNode<BridgeOutboundCommand>(count: 1, errors: 0);
        var received = JobNode<BridgePurchaseEvent>(count: 1, errors: 0);
        var graph = new TopologyModel { Nodes = [sent, received] };

        var result = BridgeTopology.Add(
            graph,
            [new BridgeSendEndpoint(typeof(BridgeOutboundCommand), "sqs", Queue, "orders")],
            [new BridgeListenerRegistration("sqs:orders", "sqs", Queue, null, [typeof(BridgePurchaseEvent)])]);

        result.Nodes.Where(x => x.Kind.StartsWith("broker-", StringComparison.Ordinal)).Select(x => x.Kind).Order(StringComparer.Ordinal)
            .ShouldBe([TopologyNodeKinds.BrokerSource, TopologyNodeKinds.BrokerTarget]);
        result.Edges.Count.ShouldBe(2);
    }

    [TimedFact]
    public void Add_TypeNotInTheWindow_LeavesTheGraphAlone()
    {
        var graph = new TopologyModel { Nodes = [JobNode<BridgePurchaseEvent>(count: 1, errors: 0)] };

        var result = BridgeTopology.Add(graph, [new BridgeSendEndpoint(typeof(BridgeOutboundCommand), "sqs", Queue, "orders")], []);

        result.ShouldBeSameAs(graph);
    }

    private static TopologyNodeModel JobNode<T>(long count, long errors)
    {
        var fullName = TopologyGraphBuilder.NormalizeTypeName(typeof(T).AssemblyQualifiedName!);

        return new TopologyNodeModel
        {
            Id = $"{TopologyNodeKinds.Job}:{fullName}",
            Kind = TopologyNodeKinds.Job,
            Name = typeof(T).Name,
            FullName = fullName,
            Count = count,
            Errors = errors,
        };
    }
}
