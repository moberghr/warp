namespace Warp.Core.Retry;

/// <summary>
/// The answer of a <see cref="RetryOptions.Decide"/> callback: retry on the normal schedule, retry after a
/// specific delay, or fail now. A decision can spend the remaining budget or decline to, never grant more.
/// </summary>
public sealed class RetryDecision
{
    private RetryDecision(RetryDecisionKind kind, TimeSpan? delay)
    {
        Kind = kind;
        Delay = delay;
    }

    /// <summary>Retry on the normal schedule. The default when no callback is configured.</summary>
    public static RetryDecision Retry { get; } = new(RetryDecisionKind.Retry, null);

    /// <summary>Fail now: the job ends <c>Failed</c> with reason <c>NonRetryable</c> and no retry is spent.</summary>
    public static RetryDecision Fail { get; } = new(RetryDecisionKind.Fail, null);

    public RetryDecisionKind Kind { get; }

    /// <summary>The delay for <see cref="RetryDecisionKind.RetryAfter"/>; <c>null</c> otherwise.</summary>
    public TimeSpan? Delay { get; }

    /// <summary>Retry after exactly <paramref name="delay"/> (no jitter), spending one retry.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay"/> is negative.</exception>
    public static RetryDecision RetryAfter(TimeSpan delay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);

        return new RetryDecision(RetryDecisionKind.RetryAfter, delay);
    }
}
