using Microsoft.EntityFrameworkCore;
using Warp.Bridge.Aws;
using Warp.Core;
using Warp.Core.Bridging;

namespace Warp.Test.Shared.Bridge;

public static class DemoBridgeRegistration
{
    /// <summary>
    /// Sends <see cref="OrderPlacedEvent"/> to the orders queue and <see cref="PartnerShipmentNotice"/> to the shipping
    /// partner's queue, and publishes <see cref="OrderPaidEvent"/> to the order-events SNS topic, each with its class name
    /// as the <c>Type</c> attribute (the default). Registered on BOTH apps: warp-app enqueues the job (and lists the queue as a send
    /// target), warp-worker executes it, so it needs the bridge as the job's handler.
    /// </summary>
    public static void AddDemoBridgeSend<TContext>(this IWarpBuilder<TContext> builder, DemoBridgeEndpoints endpoints)
        where TContext : DbContext
    {
        builder.UseAwsBridge(x =>
        {
            x.Send<OrderPlacedEvent>().ToQueue(endpoints.OrdersQueueUrl);
            x.Send<PartnerShipmentNotice>().ToQueue(endpoints.PartnerShipmentsQueueUrl);
            x.Send<OrderPaidEvent>().ToTopic(endpoints.OrderEventsTopicArn);
        });
    }

    /// <summary>The three listeners; they run on the server (warp-worker), which also drains <see cref="DemoBridge.WarpQueue"/>.</summary>
    public static void AddDemoBridgeListeners<TContext>(this IWarpBuilder<TContext> builder, DemoBridgeEndpoints endpoints)
        where TContext : DbContext
    {
        // The one explicit wire name, on purpose: fulfilment names its job for what it does (FulfilOrder), not for the
        // event the orders app sent, so it maps the sender's type name to its own class.
        builder.AddSqsListener(endpoints.OrdersQueueUrl, x =>
        {
            x.Name = "sqs:fulfilment";
            x.Queue = DemoBridge.WarpQueue;
            x.Mapper = BridgeMappers.TypeAttribute().Map<FulfilOrder>(nameof(OrderPlacedEvent));
        });

        // The topic carries one kind of event: no type attribute to read, every message is a RecordOrderPayment.
        builder.AddSqsListener(endpoints.OrderEventsQueueUrl, x =>
        {
            x.Name = "sqs:order-events";
            x.Queue = DemoBridge.WarpQueue;
            x.Mapper = SqsMappers.Sns(BridgeMappers.OneType<RecordOrderPayment>());
        });

        // The supplier sends several kinds, named by its Type attribute; StockLevelChanged is the one we take, and our
        // job class has the same name, so Map<T>() needs no wire name. Anything else becomes an issue (unmappable).
        builder.AddSqsListener(endpoints.SupplierQueueUrl, x =>
        {
            x.Name = "sqs:supplier-stock";
            x.Queue = DemoBridge.WarpQueue;
            x.Mapper = BridgeMappers.TypeAttribute().Map<StockLevelChanged>();
        });
    }
}
