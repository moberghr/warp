namespace Warp.Core.Retry;

/// <summary>What a <see cref="RetryOptions.Decide"/> callback chose for a failed attempt.</summary>
public enum RetryDecisionKind
{
    /// <summary>Retry on the normal schedule (the configured delays and jitter).</summary>
    Retry = 1,

    /// <summary>Retry after <see cref="RetryDecision.Delay"/>, exactly, spending one retry.</summary>
    RetryAfter = 2,

    /// <summary>Fail now without spending the remaining retries.</summary>
    Fail = 3,
}
