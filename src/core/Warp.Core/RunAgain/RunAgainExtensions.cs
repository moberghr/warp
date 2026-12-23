using Warp.Core.Handlers;

namespace Warp.Core.RunAgain;

/// <summary>
/// Lets a handler end its run with "not yet, run me again later" (needs <c>opt.AddRunAgain()</c>).
/// </summary>
public static class RunAgainExtensions
{
    /// <summary>
    /// Asks for this job to run again after <paramref name="delay"/> once the handler returns: the same job row
    /// goes back to <c>Scheduled</c>, with the same id and trace. Not a failure and not a retry: the retry count is
    /// untouched and the outcome is counted as <c>stats:requeued-run-again</c>. Past the limit
    /// (<see cref="RunAgainLimitAttribute"/>, else the default given to <c>AddRunAgain</c>) the job ends
    /// <c>Failed</c> with <c>OutcomeReason.RunAgainLimitReached</c>. Called twice, the last delay wins. If the
    /// handler then throws, the exception decides (retry or failure) and the request is dropped.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay"/> is zero or negative.</exception>
    /// <exception cref="InvalidOperationException">
    /// The run-again addon is not registered, or the call is not inside a running job (a standalone in-memory send,
    /// or a nested one with <c>Mediator.ScopePerSend</c> on). A send made from inside a job's handler shares that
    /// job's context, so the call asks for the enclosing job to run again.
    /// </exception>
    public static void RunAgainIn(this IJobContext context, TimeSpan delay)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(delay, TimeSpan.Zero);

        if (context is not JobContext { RunAgainArmed: true } jobContext)
        {
            throw new InvalidOperationException(
                "RunAgainIn needs the run-again addon: call opt.AddRunAgain() when configuring Warp. It applies only to a job or message handler run by a Warp worker.");
        }

        jobContext.RunAgainDelay = delay;
    }

    /// <summary>How many times this job has been run again so far; 0 on its first run.</summary>
    public static int RunAgainCount(this IJobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Read from the dictionary, not through GetMetadata: that call re-points the context at a copy.
        return context.Metadata.TryGetValue(nameof(IRunAgainMetadata.RunAgainCount), out var value)
            ? Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture)
            : 0;
    }
}
