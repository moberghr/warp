namespace Warp.Core.Retry;

public sealed class RetryOptions
{
    public int MaxRetries { get; set; }

    public int[] Delays { get; set; } = [15, 60, 300];

    /// <summary>
    /// Multiplicative jitter factor applied to each retry delay. Clamped to [0, 1].
    /// Formula: delay * (1 + JitterFactor * rand(-1, 1)). Default 0.0 (no jitter).
    /// </summary>
    public double JitterFactor { get; set; }

    /// <summary>
    /// Decides, per exception, what happens to a failed attempt that still has retry budget:
    /// <see cref="RetryDecision.Retry"/> (normal schedule), <see cref="RetryDecision.RetryAfter"/> (exact delay)
    /// or <see cref="RetryDecision.Fail"/> (fail now, reason <c>NonRetryable</c>). <c>null</c> (default) retries
    /// every exception. Not called once the budget is spent. A callback that throws or returns <c>null</c> is
    /// treated as <see cref="RetryDecision.Retry"/>; a throw is logged at Warning.
    /// </summary>
    public Func<RetryDecisionContext, RetryDecision>? Decide { get; set; }
}
