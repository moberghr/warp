namespace Warp.FaultSuite.Ledger;

/// <summary>
/// The job log event types and outcome stat keys the ledger reads, spelled as Warp writes them. Warp's own
/// constants are internal, so these are copies; <c>LedgerNamesTests</c> in Warp.Tests (which sees Warp's internals)
/// asserts each copy equals Warp's constant, so a rename on either side fails there.
/// </summary>
public static class LedgerStatKeys
{
    public const string Succeeded = "stats:succeeded";
    public const string Failed = "stats:failed";
    public const string Requeued = "stats:requeued";
    public const string RequeuedRecovery = "stats:requeued-recovery";

    public static readonly string[] All = [Succeeded, Failed, Requeued, RequeuedRecovery];
}

public static class LedgerEventTypes
{
    // A handler's own log line and progress report: rows the reader leaves out.
    public const string Log = "Log";
    public const string Progress = "Progress";

    public const string Processing = "Processing";
    public const string Enqueued = "Enqueued";
    public const string Scheduled = "Scheduled";
    public const string Requeued = "Requeued";
    public const string Completed = "Completed";
    public const string Failed = "Failed";
    public const string Deleted = "Deleted";
    public const string Cancelled = "Cancelled";
    public const string CancellationRequested = "CancellationRequested";

    /// <summary>
    /// The message of the Enqueued row a stopping worker writes for a job whose handler never started; a Wait-mode
    /// limit's hand-back has another. Warp's text (its worker's NeverStartedHandBack), compared as written.
    /// </summary>
    public const string StopHandBackMessage = "Handed back to the queue: the server stopped before the handler started";

    public static bool IsTerminal(string eventType) =>
        string.Equals(eventType, Completed, StringComparison.Ordinal)
        || string.Equals(eventType, Failed, StringComparison.Ordinal)
        || string.Equals(eventType, Deleted, StringComparison.Ordinal);
}
