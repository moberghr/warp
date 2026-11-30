namespace Warp.Core.Retry;

/// <summary>What a <see cref="RetryOptions.Decide"/> callback sees about the attempt that just failed.</summary>
public sealed class RetryDecisionContext
{
    public required Exception Exception { get; init; }

    /// <summary>1-based number of the attempt that just failed (1 = the first execution).</summary>
    public required int Attempt { get; init; }

    /// <summary>The resolved retry budget for this job (metadata, attribute or global options).</summary>
    public required int MaxRetries { get; init; }

    /// <summary>The job or message contract type.</summary>
    public required Type RequestType { get; init; }

    /// <summary>The handler type when known; for a routed message child, the handler it was routed to.</summary>
    public Type? HandlerType { get; init; }

    public required Guid JobId { get; init; }
}
