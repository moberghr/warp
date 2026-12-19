namespace Warp.Core.Services;

/// <summary>
/// The <c>JobLog.EventType</c> values Warp writes, one home for writers and readers alike: rule 8.33 counts one
/// increment per <see cref="Requeued"/> row, and the read side tells lifecycle rows from the handler's own by value.
/// </summary>
internal static class JobLogEventTypes
{
    /// <summary>
    /// Written by the handler's own logger (the <c>JobLog</c> entity default). Unbounded per job.
    /// </summary>
    public const string Log = "Log";

    /// <summary>
    /// Written by <c>IJobContext.ReportProgress</c>, one row per changed value per bar.
    /// </summary>
    public const string Progress = "Progress";

    public const string Created = "Created";

    public const string Routed = "Routed";

    public const string Processing = "Processing";

    public const string Enqueued = "Enqueued";

    public const string Scheduled = "Scheduled";

    public const string Requeued = "Requeued";

    public const string Completed = "Completed";

    public const string Failed = "Failed";

    public const string Deleted = "Deleted";

    public const string Cancelled = "Cancelled";

    public const string CancellationRequested = "CancellationRequested";
}
