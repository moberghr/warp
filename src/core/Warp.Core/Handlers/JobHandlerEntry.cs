using System.ComponentModel;
using Warp.Core.Logging;

namespace Warp.Core.Handlers;

/// <summary>
/// Called by the job dispatch, Warp's own and the source-generated one, to tell the worker whether the pipeline
/// reached the handler: an exception from a behaviour before it ends an attempt that never ran. Not for application
/// code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class JobHandlerEntry
{
    /// <summary>At the start of a job's dispatch, before its behaviours. Pass the result to <see cref="Enter"/>.</summary>
    public static object? Begin()
    {
        var execution = JobExecutionContext.Current;
        execution?.ReportsHandlerEntry = true;

        return execution;
    }

    /// <summary>Right before the handler is called.</summary>
    public static void Enter(object? execution)
    {
        if (execution is JobExecutionInfo info)
        {
            info.HandlerEntered = true;
        }
    }
}
