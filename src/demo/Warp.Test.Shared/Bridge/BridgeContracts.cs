using Microsoft.Extensions.Logging;
using Warp.Core;
using Warp.Core.Handlers;

namespace Warp.Test.Shared.Bridge;

// Job types of the SQS bridge demo. Every payload carries a Reference the seed endpoints generate, so a test
// (or a person) can find the job a given message turned into.

/// <summary>Sent to the warp-orders SQS queue by the bridge, which is its handler: no local handler may exist.</summary>
public class OrderShippedEvent : IJob
{
    public string OrderId { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;
}

/// <summary>What warp-worker makes of an OrderShipped message it receives from warp-orders.</summary>
public class ShipmentNotice : IJob
{
    public string OrderId { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;
}

/// <summary>A PaymentCaptured event published to the warp-payment-events SNS topic.</summary>
public class PaymentCapturedNotice : IJob
{
    public string PaymentId { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;
}

/// <summary>A StockChanged message a partner system (not Warp) put on warp-partner.</summary>
public class PartnerStockChanged : IJob
{
    public string Sku { get; set; } = string.Empty;

    public int Quantity { get; set; }

    public string Reference { get; set; } = string.Empty;
}

public class ShipmentNoticeHandler : IJobHandler<ShipmentNotice>
{
    private readonly ILogger<ShipmentNoticeHandler> _logger;

    public ShipmentNoticeHandler(ILogger<ShipmentNoticeHandler> logger)
    {
        _logger = logger;
    }

    public Task HandleAsync(ShipmentNotice message, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Order {OrderId} shipped", message.OrderId);

        return Task.CompletedTask;
    }
}

public class PaymentCapturedNoticeHandler : IJobHandler<PaymentCapturedNotice>
{
    private readonly ILogger<PaymentCapturedNoticeHandler> _logger;

    public PaymentCapturedNoticeHandler(ILogger<PaymentCapturedNoticeHandler> logger)
    {
        _logger = logger;
    }

    public Task HandleAsync(PaymentCapturedNotice message, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Payment {PaymentId} captured", message.PaymentId);

        return Task.CompletedTask;
    }
}

public class PartnerStockChangedHandler : IJobHandler<PartnerStockChanged>
{
    private readonly ILogger<PartnerStockChangedHandler> _logger;

    public PartnerStockChangedHandler(ILogger<PartnerStockChangedHandler> logger)
    {
        _logger = logger;
    }

    public Task HandleAsync(PartnerStockChanged message, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Partner stock for {Sku} is now {Quantity}", message.Sku, message.Quantity);

        return Task.CompletedTask;
    }
}
