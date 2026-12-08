using System.Diagnostics;

namespace Warp.Core.Bridging;

internal static class BridgeTrace
{
    private const string ReceiveActivityName = "bridge receive";

    // Listen to "Warp.Bridging" to export the receive span; the received job's span is its child.
    private static readonly ActivitySource Source = new("Warp.Bridging");

    // The send handler's own span when tracing is on; otherwise the job's trace with a fresh span, so a
    // receiving Warp still joins the sender's trace.
    public static string CurrentTraceParent(Guid jobTraceId)
    {
        if (Activity.Current is { IdFormat: ActivityIdFormat.W3C, Id: { } id })
        {
            return id;
        }

        return $"00-{jobTraceId:N}-{ActivitySpanId.CreateRandom().ToHexString()}-01";
    }

    // The trace id a message carries, as Warp stores trace ids; null without a usable traceparent.
    public static Guid? TraceId(string? traceParent) =>
        traceParent is not null
            && ActivityContext.TryParse(traceParent, traceState: null, out var context)
            && Guid.TryParseExact(context.TraceId.ToHexString(), "N", out var id)
            ? id
            : null;

    // Started around each publish so Publisher reads the sender's trace from Activity.Current; null when the
    // message carries no usable trace context (the job then roots its own trace). Without a listener on the
    // source the span is still started by hand, so the job keeps the sender's trace id.
    public static Activity? StartReceiveActivity(string? traceParent)
    {
        if (traceParent is null || !ActivityContext.TryParse(traceParent, traceState: null, out var context))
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
}
