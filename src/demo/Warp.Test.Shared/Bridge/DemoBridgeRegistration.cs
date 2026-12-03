using Microsoft.EntityFrameworkCore;
using Warp.Bridge.Sqs;
using Warp.Core;
using Warp.Core.Bridging;

namespace Warp.Test.Shared.Bridge;

public static class DemoBridgeRegistration
{
    /// <summary>
    /// Sends <see cref="OrderPlacedEvent"/> to the orders queue. Registered on BOTH apps: warp-app enqueues the job (and
    /// lists the queue as a send target), warp-worker executes it, so it needs the bridge as the job's handler.
    /// </summary>
    public static void AddDemoBridgeSend<TContext>(this IWarpBuilder<TContext> builder, DemoBridgeEndpoints endpoints)
        where TContext : DbContext
    {
        builder.UseSqsBridge(x => x
            .Send<OrderPlacedEvent>()
            .ToQueue(endpoints.OrdersQueueUrl)
            .TypeAttribute(DemoBridge.TypeAttribute, DemoBridge.OrderPlacedType));
    }

    /// <summary>The three listeners; they run on the server (warp-worker), which also drains <see cref="DemoBridge.WarpQueue"/>.</summary>
    public static void AddDemoBridgeListeners<TContext>(this IWarpBuilder<TContext> builder, DemoBridgeEndpoints endpoints)
        where TContext : DbContext
    {
        builder.AddSqsListener(endpoints.OrdersQueueUrl, x =>
        {
            x.Name = "sqs:fulfilment";
            x.Queue = DemoBridge.WarpQueue;
            x.Mapper = BridgeMappers.TypeAttribute(DemoBridge.TypeAttribute)
                .Map<FulfilOrder>(DemoBridge.OrderPlacedType);
        });

        builder.AddSqsListener(endpoints.OrderEventsQueueUrl, x =>
        {
            x.Name = "sqs:order-events";
            x.Queue = DemoBridge.WarpQueue;
            x.Mapper = SqsMappers.Sns(BridgeMappers.TypeAttribute(DemoBridge.TypeAttribute)
                .Map<RecordOrderPayment>(DemoBridge.OrderPaidType));
        });

        builder.AddSqsListener(endpoints.SupplierQueueUrl, x =>
        {
            x.Name = "sqs:supplier-stock";
            x.Queue = DemoBridge.WarpQueue;
            x.Mapper = BridgeMappers.TypeAttribute(DemoBridge.TypeAttribute)
                .Map<UpdateStockLevel>(DemoBridge.StockLevelChangedType);
        });
    }
}
