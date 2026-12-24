using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Warp.Core.Handlers;

/// <summary>
/// The activity source and meter named <c>Warp</c>, and the mediator's instruments on them. Warp.Core reports on
/// the same two instances (<c>WarpTelemetry</c>), so a process has one source and one meter. Not for application
/// code: subscribe by the name <c>Warp</c>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class WarpMediatorTelemetry
{
    internal const string KindRequest = "request";
    internal const string KindStream = "stream";
    internal const string ErrorType = "error.type";

    private const string Name = "Warp";
    private const string Process = "process";

    public static readonly ActivitySource ActivitySource = new(Name);
    public static readonly Meter Meter = new(Name);

    public static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(
        "warp.mediator.duration",
        unit: "ms",
        description: "Duration of in-memory IRequest/IStreamRequest execution through IMediator");

    public static readonly UpDownCounter<long> InFlight = Meter.CreateUpDownCounter<long>(
        "warp.mediator.in_flight",
        unit: "{request}",
        description: "Number of in-memory mediator requests currently executing");

    /// <summary>
    /// Starts an Internal-kind span for one send or stream, named <c>process &lt;requestType&gt;</c>. Null when
    /// nothing listens.
    /// </summary>
    public static Activity? StartActivity(string requestType, string responseType, string mediatorKind)
    {
        var activity = ActivitySource.StartActivity($"{Process} {requestType}", ActivityKind.Internal);
        if (activity == null)
        {
            return null;
        }

        activity.SetTag("messaging.system", "warp");
        activity.SetTag("messaging.operation.name", Process);
        activity.SetTag("messaging.operation.type", Process);
        activity.SetTag("messaging.destination.name", requestType);
        activity.SetTag("warp.mediator.kind", mediatorKind);
        activity.SetTag("warp.mediator.response_type", responseType);

        return activity;
    }

    internal static void Fail(Activity? activity, Exception exception)
    {
        if (activity is null)
        {
            return;
        }

        var message = exception.Message;
        activity.SetStatus(ActivityStatusCode.Error, message.Length <= 256 ? message : message[..256]);
        activity.SetTag(ErrorType, exception.GetType().FullName);
    }
}
