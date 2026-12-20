using Warp.Core.Data.Entities;

namespace Warp.Core.BackgroundServices;

/// <summary>
/// Persists a batch of <see cref="BackgroundServiceLog"/> entries in a single round-trip.
/// Resolved via DI scope per flush by <c>BackgroundServiceLogCollector</c>.
/// </summary>
#pragma warning disable S1133 // Removed in 11.0; kept until then so code that names it still compiles.
[Obsolete("Warp's own background-service machinery: an application registers services with opt.AddBackgroundService<T>() and reads their state through IBackgroundServiceQueryService. Will be internal in 11.0.")]
#pragma warning restore S1133
public interface IBackgroundServiceLogStore
{
    /// <summary>
    /// Inserts all <paramref name="entries"/> in a single batched write.
    /// </summary>
    Task InsertManyAsync(IReadOnlyList<BackgroundServiceLog> entries, CancellationToken ct);
}
