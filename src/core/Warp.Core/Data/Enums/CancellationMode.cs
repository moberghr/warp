namespace Warp.Core.Enums;

/// <summary>
/// What was asked of a running job, stored on its row until the worker running it has stopped the handler.
/// Any value other than <see cref="None"/> makes the worker cancel the handler's token; the value says how the
/// job ends once the handler has stopped.
/// </summary>
public enum CancellationMode
{
    /// <summary>No cancellation was requested.</summary>
    None = 0,

    /// <summary>Delete: the handler is cancelled and the job ends <c>Deleted</c>.</summary>
    Graceful = 1,

    /// <summary>
    /// Cancel: the handler is cancelled and the job ends <c>Failed</c> with <see cref="OutcomeReason.Cancelled"/>,
    /// without being retried. A worker that predates this value still cancels the handler and ends the job
    /// <c>Deleted</c>.
    /// </summary>
    GracefulFail = 2,
}
