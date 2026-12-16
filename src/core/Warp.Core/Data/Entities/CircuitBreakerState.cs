using Warp.Core.CircuitBreaker;

namespace Warp.Core.Data.Entities;

public class CircuitBreakerState
{
    public string GroupKey { get; set; } = string.Empty;

    public int FailureCount { get; set; }

    /// <summary>
    /// While <see cref="CircuitState.Open"/>: when the circuit may be probed. While
    /// <see cref="CircuitState.HalfOpen"/>: until when the running probe holds the probe slot.
    /// </summary>
    public DateTime? OpenUntil { get; set; }

    public DateTime LastFailureAt { get; set; }

    public CircuitState State { get; set; } = CircuitState.Closed;
}
