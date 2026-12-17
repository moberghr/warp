namespace Warp.Core.Logging;

internal class JobExecutionInfo
{
    public Guid JobId { get; set; }

    public Guid TraceId { get; set; }

    // Set by the worker when the handler threw or was cancelled, before its scope is disposed: what the
    // attempt staged is then discarded on purpose, and the unsaved-staged-jobs warning stays quiet.
    public bool HandlerFailed { get; set; }

    // Set by JobDispatcher.ExecuteHandlerCore, the one way into a job's dispatch: false while the worker is still
    // building what the dispatch needs (the handler scope, the job's context, the handler found by type).
    public bool DispatchStarted { get; set; }

    // Set by the job dispatch (JobHandlerEntry): whether it reports the handler's entry at all, and whether the
    // handler was entered. A dispatch generated before these existed reports nothing, and is taken to have run it.
    public bool ReportsHandlerEntry { get; set; }

    public bool HandlerEntered { get; set; }

    // False when the attempt never reached the handler: it failed before the dispatch began, or the dispatch said
    // the pipeline stopped short of it. What threw then (a service or a policy store read once the host's services
    // are disposed, #446) ended an attempt that never ran.
    public bool HandlerMayHaveRun => DispatchStarted && (!ReportsHandlerEntry || HandlerEntered);
}

internal static class JobExecutionContext
{
    private static readonly AsyncLocal<JobExecutionInfo?> _current = new();

    public static JobExecutionInfo? Current
    {
        get => _current.Value;
        set => _current.Value = value;
    }
}
