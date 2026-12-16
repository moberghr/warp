using Warp.Core.Data.Entities;

namespace Warp.Core.CircuitBreaker;

public interface ICircuitBreakerStore
{
    Task<CircuitBreakerState?> GetAsync(string groupKey, CancellationToken cancellationToken);

    Task ResetAsync(string groupKey, CancellationToken cancellationToken);

    Task RecordFailureAsync(string groupKey, int threshold, TimeSpan duration, DateTime now, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically transitions a circuit from <see cref="CircuitState.Open"/> to
    /// <see cref="CircuitState.HalfOpen"/> when <c>OpenUntil &lt;= now</c>. Returns
    /// <c>true</c> when this caller wins the probe slot; <c>false</c> if another worker
    /// already took it (or the circuit is no longer open). Callers that win proceed with
    /// a single handler execution as the recovery probe; callers that lose reschedule.
    /// </summary>
    Task<bool> TryBeginProbeAsync(string groupKey, DateTime now, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the probe slot until <paramref name="probeUntil"/>: the same transition as
    /// <see cref="TryBeginProbeAsync(string, DateTime, CancellationToken)"/>, and additionally takes over a
    /// <see cref="CircuitState.HalfOpen"/> circuit whose previous probe let its own deadline pass (its
    /// process died). The deadline is stored in <c>OpenUntil</c>, which is how every caller sees whether a
    /// probe still holds the slot.
    /// <para>
    /// The default implementation ignores the deadline, so a store that does not implement this member
    /// keeps a circuit half-open until its probe answers, however long that takes.
    /// </para>
    /// </summary>
    Task<bool> TryBeginProbeAsync(string groupKey, DateTime now, DateTime probeUntil, CancellationToken cancellationToken)
        => TryBeginProbeAsync(groupKey, now, cancellationToken);

    /// <summary>
    /// Gives the probe slot back without an answer about the dependency (the probe was cancelled, deleted or
    /// rescheduled): <see cref="CircuitState.HalfOpen"/> → <see cref="CircuitState.Open"/> with
    /// <c>OpenUntil = now</c>, so the next job probes. <paramref name="probeUntil"/> is the deadline the
    /// caller took the slot with; a slot another probe has taken over since is left alone. The default
    /// implementation does nothing.
    /// </summary>
    Task ReleaseProbeAsync(string groupKey, DateTime probeUntil, DateTime now, CancellationToken cancellationToken)
        => Task.CompletedTask;
}
