using Microsoft.EntityFrameworkCore;
using Warp.Bridge.Sqs;
using Warp.Core;
using Warp.Core.Bridging;

namespace Warp.Test.Shared.Bridge;

public static class DemoBridgeRegistration
{
    /// <summary>
    /// Sends <see cref="OrderShippedEvent"/> to warp-orders. Registered on BOTH apps: warp-app enqueues the job (and
    /// lists the queue as a send target), warp-worker executes it, so it needs the bridge as the job's handler.
    /// </summary>
    public static void AddDemoBridgeSend<TContext>(this IWarpBuilder<TContext> builder, DemoBridgeEndpoints endpoints)
        where TContext : DbContext
    {
        builder.UseSqsBridge(x => x
            .Send<OrderShippedEvent>()
            .ToQueue(endpoints.OrdersQueueUrl)
            .TypeAttribute(DemoBridge.TypeAttribute, DemoBridge.OrderShippedType));
    }

    /// <summary>The three listeners; they run on the server (warp-worker), which also drains <see cref="DemoBridge.WarpQueue"/>.</summary>
    public static void AddDemoBridgeListeners<TContext>(this IWarpBuilder<TContext> builder, DemoBridgeEndpoints endpoints)
        where TContext : DbContext
    {
        builder.AddSqsListener(endpoints.OrdersQueueUrl, x =>
        {
            x.Name = "sqs:orders";
            x.Queue = DemoBridge.WarpQueue;
            x.Mapper = BridgeMappers.TypeAttribute(DemoBridge.TypeAttribute)
                .Map<ShipmentNotice>(DemoBridge.OrderShippedType);
        });

        builder.AddSqsListener(endpoints.PaymentsQueueUrl, x =>
        {
            x.Name = "sqs:payments";
            x.Queue = DemoBridge.WarpQueue;
            x.Mapper = SqsMappers.Sns(BridgeMappers.TypeAttribute(DemoBridge.TypeAttribute)
                .Map<PaymentCapturedNotice>(DemoBridge.PaymentCapturedType));
        });

        builder.AddSqsListener(endpoints.PartnerQueueUrl, x =>
        {
            x.Name = "sqs:partner";
            x.Queue = DemoBridge.WarpQueue;
            x.Mapper = BridgeMappers.TypeAttribute(DemoBridge.TypeAttribute)
                .Map<PartnerStockChanged>(DemoBridge.StockChangedType);
        });
    }
}
