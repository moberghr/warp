#if !NET11_0_OR_GREATER
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Warp.Provider.Sqlite;

// One native open at a time per Microsoft.Data.Sqlite connection pool, for every connection EF opens on Warp's contexts and
// the application's (SqliteServerContextConfigurator, SqliteApplicationContextInterceptors).
//
// Needed for Microsoft.Data.Sqlite 10.x. Its SqliteConnectionInternal.Activate marks a pooled connection active BEFORE it
// records the SqliteConnection that now owns it, outside the pool's lock; an Open that meanwhile finds the pool empty with
// an even count runs ReclaimLeakedConnections, takes that connection (active, no owner) for a leaked one and pushes it back
// into the pool. Two SqliteConnections then share one native handle, and the handle sits in the pool twice for the rest of
// the pool's life: opens and closes fail with SQLITE_BUSY ("unable to delete/modify user-function due to active
// statements", "database is locked", "not an error"), including after a handler's write has committed. Microsoft.Data.Sqlite
// 11.0.0 records the owner first, which closes the window; remove this when Warp stops supporting 10.x. Compiled and
// registered only for net10.0 (SqliteInterceptors): the net11.0 build references 11.0.0.
//
// The connection is opened HERE, inside the lock, and EF's own open then finds it open and does nothing (an open
// SqliteConnection's Open returns at once): the lock never waits for a later EF event, so an interceptor after this one
// that throws, or an open that is cancelled, cannot leave it held. EF still counts the connection as opened by itself (it
// checked the state before raising ConnectionOpening) and closes it as usual. Everything EF's SQLite provider sets up for
// an open (functions, aggregates, collations, SpatiaLite, the default timeout) is registered on the SqliteConnection when
// EF creates it and applied by SqliteConnection.Open itself, so opening it here skips nothing.
//
// A pool is what Microsoft.Data.Sqlite keys it by: the exact connection string. A connection it does not pool (in memory,
// no data source, Pooling=False) takes no lock, nor does a connection of another provider.
internal sealed class SqlitePoolOpenInterceptor : DbConnectionInterceptor
{
    public static readonly SqlitePoolOpenInterceptor Instance = new();

    // Null for a connection string Microsoft.Data.Sqlite does not pool. One entry per connection string the process opens.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim?> Locks = new(StringComparer.Ordinal);

    private SqlitePoolOpenInterceptor()
    {
    }

    public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        if (LockOf(connection) is not { } pool)
        {
            return result;
        }

        // No bound, as SqliteConnection.Open has none: the lock is held only across one native open of a local file,
        // which returns or fails on its own and takes no other lock, gate or EF event inside (the connection is opened
        // directly, not through EF), so a waiter waits at most for the opens queued before it.
        pool.Wait();
        try
        {
            connection.Open();
        }
        finally
        {
            pool.Release();
        }

        return result;
    }

    public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (LockOf(connection) is not { } pool)
        {
            return result;
        }

        await pool.WaitAsync(cancellationToken);
        try
        {
            await connection.OpenAsync(cancellationToken);
        }
        finally
        {
            pool.Release();
        }

        return result;
    }

    // The lock of the pool a connection opens from, or null when it is not a closed, pooled SQLite connection.
    internal static SemaphoreSlim? LockOf(DbConnection connection) =>
        connection is SqliteConnection { State: ConnectionState.Closed } sqlite ? LockOf(sqlite.ConnectionString) : null;

    internal static SemaphoreSlim? LockOf(string connectionString) =>
        Locks.GetOrAdd(connectionString, static x => IsPooled(x) ? new SemaphoreSlim(1, 1) : null);

    // Microsoft.Data.Sqlite's own rule (SqliteConnectionFactory.GetPoolGroup).
    private static bool IsPooled(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);

        return builder.Pooling
            && builder.Mode != SqliteOpenMode.Memory
            && builder.DataSource.Length > 0
            && !string.Equals(builder.DataSource, ":memory:", StringComparison.Ordinal);
    }
}
#endif
