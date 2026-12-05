using Microsoft.Extensions.Logging;
using Warp.Core;
using Warp.Core.Handlers;

namespace Warp.Test.Shared.Bridge;

// Job types of the SQS bridge demo, an order flow. Every payload carries a Reference the seed endpoints generate, so
// a test (or a person) can find the job a given message turned into.

/// <summary>
/// An order was placed: sent to the orders SQS queue (type attribute OrderPlacedEvent) by the bridge, which is its
/// handler, so no local handler may exist. (Not the saga's OrderPlaced message, hence the suffix.)
/// </summary>
public class OrderPlacedEvent : IJob
{
    public string OrderId { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;
}

/// <summary>
/// Tells a shipping partner an order is ready: sent to the partner-shipments queue by the bridge (its handler), which
/// nothing in Warp listens on, so the queue is send-only on the dashboard.
/// </summary>
public class PartnerShipmentNotice : IJob
{
    public string OrderId { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;
}

/// <summary>
/// An order was paid: published to the order-events SNS topic by the bridge (its handler), which fans it out to every
/// queue subscribed to the topic; fulfilment-order-events is one, received back as a <see cref="RecordOrderPayment"/>.
/// </summary>
public class OrderPaidEvent : IJob
{
    public string OrderId { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;
}

/// <summary>What the fulfilment side makes of an OrderPlaced message it receives from the orders queue.</summary>
public class FulfilOrder : IJob
{
    public string OrderId { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;
}

/// <summary>What the fulfilment side makes of an OrderPaid event it receives through the order-events SNS topic.</summary>
public class RecordOrderPayment : IJob
{
    public string OrderId { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;
}

/// <summary>A StockLevelChanged message a supplier system (not Warp) put on the supplier-stock queue; the job is named like the message.</summary>
public class StockLevelChanged : IJob
{
    public string Sku { get; set; } = string.Empty;

    public int Quantity { get; set; }

    public string Reference { get; set; } = string.Empty;
}

public class FulfilOrderHandler : IJobHandler<FulfilOrder>
{
    private readonly ILogger<FulfilOrderHandler> _logger;

    public FulfilOrderHandler(ILogger<FulfilOrderHandler> logger)
    {
        _logger = logger;
    }

    public Task HandleAsync(FulfilOrder message, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Fulfilling order {OrderId}", message.OrderId);

        return Task.CompletedTask;
    }
}

public class RecordOrderPaymentHandler : IJobHandler<RecordOrderPayment>
{
    private readonly ILogger<RecordOrderPaymentHandler> _logger;

    public RecordOrderPaymentHandler(ILogger<RecordOrderPaymentHandler> logger)
    {
        _logger = logger;
    }

    public Task HandleAsync(RecordOrderPayment message, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Order {OrderId} paid", message.OrderId);

        return Task.CompletedTask;
    }
}

public class StockLevelChangedHandler : IJobHandler<StockLevelChanged>
{
    private readonly ILogger<StockLevelChangedHandler> _logger;

    public StockLevelChangedHandler(ILogger<StockLevelChangedHandler> logger)
    {
        _logger = logger;
    }

    public Task HandleAsync(StockLevelChanged message, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Supplier stock for {Sku} is now {Quantity}", message.Sku, message.Quantity);

        return Task.CompletedTask;
    }
}
