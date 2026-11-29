using Microsoft.EntityFrameworkCore;

namespace Warp.Core.Data;

/// <summary>
/// Tells EF Core's optimistic-concurrency conflict (a row the save expected was gone or changed) from a provider
/// failure that a provider reports AS a <see cref="DbUpdateConcurrencyException"/>.
/// </summary>
internal static class ConcurrencyConflicts
{
    // EF raises its own conflict from the affected-row count and attaches no inner exception. Npgsql's EF provider 11
    // also throws DbUpdateConcurrencyException for a serialization failure (40001) or deadlock (40P01) during
    // SaveChanges, with the PostgresException inside: a failed statement, not a lost row. Under EF 10 that was a plain
    // DbUpdateException, so a catch that reads "the row is no longer ours" must leave it to the failure path.
    public static bool IsRowConflict(DbUpdateConcurrencyException ex) => ex.InnerException is null;
}
