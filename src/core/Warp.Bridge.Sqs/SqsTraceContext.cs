using System.Diagnostics;

namespace Warp.Bridge.Sqs;

internal static class SqsTraceContext
{
    private const string ReceiveActivityName = "sqs receive";

    // Listen to "Warp.Bridge.Sqs" to export the receive span; the job's span is its child.
    private static readonly ActivitySource Source = new("Warp.Bridge.Sqs");

    // The handler's own span when tracing is on; otherwise the job's trace with a fresh span, so a receiving
    // Warp still joins the sender's trace.
    public static string CurrentTraceParent(Guid jobTraceId)
    {
        if (Activity.Current is { IdFormat: ActivityIdFormat.W3C, Id: { } id })
        {
            return id;
        }

        return $"00-{jobTraceId:N}-{ActivitySpanId.CreateRandom().ToHexString()}-01";
    }

    // Started around each publish so Publisher reads the sender's trace from Activity.Current; null when the
    // message carries no usable trace context. Without a listener on the source the span is still started, by
    // hand, so the job keeps the sender's trace id; its parent span is then one no exporter saw.
    public static Activity? StartReceiveActivity(string? traceParent, string? awsTraceHeader)
    {
        var parent = Parse(traceParent) ?? ParseAwsTraceHeader(awsTraceHeader);
        if (parent is not { } context)
        {
            return null;
        }

        var activity = Source.StartActivity(ReceiveActivityName, ActivityKind.Consumer, context);
        if (activity is not null)
        {
            return activity;
        }

        activity = new Activity(ReceiveActivityName);
        activity.SetParentId(context.TraceId, context.SpanId, context.TraceFlags);

        return activity.Start();
    }

    internal static ActivityContext? Parse(string? traceParent)
    {
        return traceParent is not null && ActivityContext.TryParse(traceParent, traceState: null, out var context)
            ? context
            : null;
    }

    // X-Ray: Root=1-{8 hex epoch}-{24 hex};Parent={16 hex};Sampled=1. The W3C trace id is the 32 hex digits of
    // the root without the version and dashes.
    internal static ActivityContext? ParseAwsTraceHeader(string? header)
    {
        if (string.IsNullOrEmpty(header))
        {
            return null;
        }

        string? root = null;
        string? parent = null;
        var sampled = false;
        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }

            var key = part[..separator];
            var value = part[(separator + 1)..];
            if (string.Equals(key, "Root", StringComparison.Ordinal))
            {
                root = value;
            }
            else if (string.Equals(key, "Parent", StringComparison.Ordinal))
            {
                parent = value;
            }
            else if (string.Equals(key, "Sampled", StringComparison.Ordinal))
            {
                sampled = string.Equals(value, "1", StringComparison.Ordinal);
            }
        }

        var rootParts = root?.Split('-');
        if (rootParts is not { Length: 3 } || rootParts[1].Length != 8 || rootParts[2].Length != 24 || parent is not { Length: 16 })
        {
            return null;
        }

        var traceParent = $"00-{rootParts[1]}{rootParts[2]}-{parent}-{(sampled ? "01" : "00")}";

        return Parse(traceParent);
    }
}
