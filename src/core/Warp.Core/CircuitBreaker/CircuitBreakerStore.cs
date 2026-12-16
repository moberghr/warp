using Microsoft.EntityFrameworkCore;
using Warp.Core.Data;
using Warp.Core.Data.Entities;

namespace Warp.Core.CircuitBreaker;

/// <summary>
/// The circuit breaker's state rows, on Warp's own context opened only when a job asks (rule 6.17):
/// never the application's context.
/// </summary>
internal sealed class CircuitBreakerStore : ICircuitBreakerStore
{
    private readonly DeferredWarpContext _warp;
    private readonly IDatabaseExceptionClassifier _exceptionClassifier;

    public CircuitBreakerStore(DeferredWarpContext warp, IDatabaseExceptionClassifier exceptionClassifier)
    {
        _warp = warp;
        _exceptionClassifier = exceptionClassifier;
    }

    public Task<CircuitBreakerState?> GetAsync(string groupKey, CancellationToken cancellationToken)
    {
        return _warp.Context.Set<CircuitBreakerState>()
            .AsNoTracking()
            .Where(x => x.GroupKey == groupKey)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task ResetAsync(string groupKey, CancellationToken cancellationToken)
    {
        await _warp.Context.Set<CircuitBreakerState>()
            .Where(x => x.GroupKey == groupKey)
            .Where(x => x.FailureCount > 0 || x.State != CircuitState.Closed)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(x => x.FailureCount, 0)
                    .SetProperty(x => x.OpenUntil, (DateTime?)null)
                    .SetProperty(x => x.State, CircuitState.Closed),
                cancellationToken);
    }

    public async Task RecordFailureAsync(string groupKey, int threshold, TimeSpan duration, DateTime now, CancellationToken cancellationToken)
    {
        var openUntilIfThreshold = now + duration;
        var affected = await _warp.Context.Set<CircuitBreakerState>()
            .Where(x => x.GroupKey == groupKey)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(x => x.FailureCount, x => x.FailureCount + 1)
                    .SetProperty(x => x.LastFailureAt, now)
                    .SetProperty(x => x.OpenUntil, x => x.FailureCount + 1 >= threshold || x.State == CircuitState.HalfOpen ? openUntilIfThreshold : x.OpenUntil)
                    .SetProperty(x => x.State, x => x.FailureCount + 1 >= threshold || x.State == CircuitState.HalfOpen ? CircuitState.Open : x.State),
                cancellationToken);

        if (affected > 0)
        {
            return;
        }

        // On the context the job already holds, not a scope of its own: this runs after the handler, and for a handler
        // that outlived its host no scope can be created then (#446). The row is let go of whatever the save did, so
        // a lost race leaves nothing tracked to send again.
        var trips = threshold <= 1;
        var entry = _warp.Context.Set<CircuitBreakerState>().Add(
            new CircuitBreakerState
            {
                GroupKey = groupKey,
                FailureCount = 1,
                LastFailureAt = now,
                OpenUntil = trips ? openUntilIfThreshold : null,
                State = trips ? CircuitState.Open : CircuitState.Closed,
            });
        try
        {
            await _warp.Context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (_exceptionClassifier.IsUniqueConstraintViolation(ex))
        {
            // Concurrent worker inserted the row first — fall back to ExecuteUpdate.
            // Non-unique DbUpdateException (CHECK, FK, column-length) skips this catch
            // and propagates so the operator sees the real constraint violation.
            await _warp.Context.Set<CircuitBreakerState>()
                .Where(x => x.GroupKey == groupKey)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(x => x.FailureCount, x => x.FailureCount + 1)
                        .SetProperty(x => x.LastFailureAt, now)
                        .SetProperty(x => x.OpenUntil, x => x.FailureCount + 1 >= threshold || x.State == CircuitState.HalfOpen ? openUntilIfThreshold : x.OpenUntil)
                        .SetProperty(x => x.State, x => x.FailureCount + 1 >= threshold || x.State == CircuitState.HalfOpen ? CircuitState.Open : x.State),
                    cancellationToken);
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }

    public async Task<bool> TryBeginProbeAsync(string groupKey, DateTime now, CancellationToken cancellationToken)
    {
        // Atomic Open → HalfOpen transition. Exactly one concurrent caller's ExecuteUpdate
        // affects a row; every other caller observes the row already in HalfOpen and returns
        // false. No distributed lock — Postgres and SQL Server both guarantee per-row
        // serialization on UPDATE.
        var affected = await _warp.Context.Set<CircuitBreakerState>()
            .Where(x => x.GroupKey == groupKey)
            .Where(x => x.State == CircuitState.Open)
            .Where(x => x.OpenUntil != null && x.OpenUntil <= now)
            .ExecuteUpdateAsync(
                s => s.SetProperty(x => x.State, CircuitState.HalfOpen),
                cancellationToken);

        return affected > 0;
    }

    public async Task<bool> TryBeginProbeAsync(string groupKey, DateTime now, DateTime probeUntil, CancellationToken cancellationToken)
    {
        // Same single-winner UPDATE as above: the winner moves OpenUntil past now, so a concurrent caller's
        // predicate no longer matches, whether it came for an open circuit or for an abandoned probe. A
        // half-open row without a deadline can only be hand-edited; it must not block its group either.
        var affected = await _warp.Context.Set<CircuitBreakerState>()
            .Where(x => x.GroupKey == groupKey)
            .Where(x =>
                (x.State == CircuitState.Open && x.OpenUntil != null && x.OpenUntil <= now)
                || (x.State == CircuitState.HalfOpen && (x.OpenUntil == null || x.OpenUntil <= now)))
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(x => x.State, CircuitState.HalfOpen)
                    .SetProperty(x => x.OpenUntil, probeUntil),
                cancellationToken);

        return affected > 0;
    }

    public async Task ReleaseProbeAsync(string groupKey, DateTime probeUntil, DateTime now, CancellationToken cancellationToken)
    {
        // The deadline identifies the probe: a takeover needs it to have passed, so it writes a later one.
        await _warp.Context.Set<CircuitBreakerState>()
            .Where(x => x.GroupKey == groupKey)
            .Where(x => x.State == CircuitState.HalfOpen)
            .Where(x => x.OpenUntil == probeUntil)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(x => x.State, CircuitState.Open)
                    .SetProperty(x => x.OpenUntil, now),
                cancellationToken);
    }
}
