namespace Warp.MemoryFootprint;

/// <summary>
/// Measurement knobs on the server builder, by property name:
/// <list type="bullet">
/// <item>knock-out: a nullable task interval set to null is never run; a non-nullable one
/// (<c>ScheduledActivationInterval</c>) is set to a day, which is never within a run.</item>
/// <item>scale: every idle cadence multiplied by a factor (the tick-rate experiments).</item>
/// </list>
/// </summary>
public static class KnockOut
{
    public static readonly string[] TaskIntervals =
    [
        "HealthCheckInterval", "ServerCleanupInterval", "ExpirationCleanupInterval", "StatisticRollupInterval",
        "MetricRollupInterval", "CounterAggregationInterval", "ErrorGroupingInterval", "SloEvaluationInterval",
        "StaleJobRecoveryInterval", "WebhookEndpointMonitorInterval", "BacklogSampleInterval",
        "RecurringJobSchedulerInterval", "MessageRoutingInterval", "OrchestrationInterval",
    ];

    // Every cadence an idle server ticks on: the server tasks, the worker's idle polling, the in-memory buffers'
    // flushes and the application heartbeat.
    public static readonly string[] IdleCadences =
    [
        .. TaskIntervals, "ScheduledActivationInterval", "PollingInterval", "MaxPollingInterval",
        "CounterBufferFlushInterval", "MetricFlushInterval", "ApplicationHeartbeatInterval",
    ];

    public static void Apply(object builder, string spec)
    {
        var names = string.Equals(spec, "all", StringComparison.Ordinal)
            ? [.. TaskIntervals, "ScheduledActivationInterval"]
            : spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var name in names)
        {
            var property = Property(builder, name);
            property.SetValue(builder, property.PropertyType == typeof(TimeSpan) ? TimeSpan.FromDays(1) : null);
        }
    }

    public static void Scale(object builder, double factor, string? only)
    {
        var names = string.IsNullOrEmpty(only)
            ? IdleCadences
            : only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var name in names)
        {
            var property = Property(builder, name);
            if (property.GetValue(builder) is TimeSpan value)
            {
                property.SetValue(builder, value * factor);
            }
        }

        // The lease TTL must cover three heartbeats (validated at startup); raise it with a slower heartbeat.
        if (Property(builder, "HealthCheckInterval").GetValue(builder) is TimeSpan beat && beat * 3 > TimeSpan.FromSeconds(30))
        {
            Property(builder, "BackgroundServiceLeaseTtl").SetValue(builder, beat * 3);
        }
    }

    private static System.Reflection.PropertyInfo Property(object builder, string name) =>
        builder.GetType().GetProperty(name) ?? throw new InvalidOperationException($"no interval property {name}");
}
