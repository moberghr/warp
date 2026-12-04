using Amazon.SQS;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Warp.Bridge.Sqs;
using Warp.Core;
using Warp.Core.Bridging;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Tests.Bridging;

namespace Warp.Tests.Bridge.Sqs;

// A listener behind the SNS envelope mapper still tells the topology which job types it produces: the envelope
// forwards its inner mapper's JobTypes, so the queue gets its receive edges like a plain TypeAttribute listener.
[Trait("Category", "NoDb")]
public class SqsTopologyTests
{
    private const string QueueUrl = "https://sqs.eu-west-1.amazonaws.com/000000000000/orders";

    [TimedFact]
    public void SnsMapper_ForwardsTheInnerMappersJobTypes()
    {
        var mapper = SqsMappers.Sns(BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent"));

        mapper.JobTypes.ShouldBe([typeof(BridgePurchaseEvent)]);
    }

    [TimedFact]
    public void Topology_SnsWrappedListener_DrawsTheReceiveEdge()
    {
        var services = new ServiceCollection();
        services.AddDbContext<SqsTopologyContext>(x => x.UseInMemoryDatabase("sqs-topology"));
        services.AddSingleton(Mock.Of<IAmazonSQS>());
        services.AddWarp<SqsTopologyContext>(opt => opt.AddSqsListener(QueueUrl, sqs =>
            sqs.Mapper = SqsMappers.Sns(BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent"))));
        using var provider = services.BuildServiceProvider();
        var listener = provider.GetServices<BridgeListenerRegistration>().ShouldHaveSingleItem();
        var job = JobNode<BridgePurchaseEvent>();

        var graph = BridgeTopology.Add(new TopologyModel { Nodes = [job] }, [], [listener]);

        var edge = graph.Edges.ShouldHaveSingleItem();
        edge.Source.ShouldBe(BridgeTopology.NodeId(TopologyNodeKinds.BrokerSource, "sqs", QueueUrl));
        edge.Target.ShouldBe(job.Id);
        edge.Kind.ShouldBe(TopologyEdgeKinds.Received);
    }

    private static TopologyNodeModel JobNode<T>()
    {
        var fullName = TopologyGraphBuilder.NormalizeTypeName(typeof(T).AssemblyQualifiedName!);

        return new TopologyNodeModel { Id = $"{TopologyNodeKinds.Job}:{fullName}", Kind = TopologyNodeKinds.Job, Name = typeof(T).Name, FullName = fullName, Count = 1 };
    }

    public sealed class SqsTopologyContext(DbContextOptions<SqsTopologyContext> options) : DbContext(options);
}
