namespace Warp.MemoryFootprint;

/// <summary>Sets server-task intervals to null (the task is then never run) for knock-out measurements.</summary>
public static class KnockOut
{
    public static readonly string[] TaskIntervals =
    [
        "HealthCheckInterval", "ServerCleanupInterval", "ExpirationCleanupInterval", "StatisticRollupInterval",
        "MetricRollupInterval", "CounterAggregationInterval", "ErrorGroupingInterval", "SloEvaluationInterval",
        "StaleJobRecoveryInterval", "WebhookEndpointMonitorInterval", "BacklogSampleInterval",
        "RecurringJobSchedulerInterval", "MessageRoutingInterval", "OrchestrationInterval",
    ];

    public static void Apply(object builder, string spec)
    {
        var names = string.Equals(spec, "all", StringComparison.Ordinal) ? TaskIntervals : spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var name in names)
        {
            var property = builder.GetType().GetProperty(name)
                ?? throw new InvalidOperationException($"no interval property {name}");
            property.SetValue(builder, null);
        }
    }
}
