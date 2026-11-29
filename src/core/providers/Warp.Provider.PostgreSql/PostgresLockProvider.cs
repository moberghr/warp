using Medallion.Threading;
using Medallion.Threading.Postgres;
using Microsoft.Extensions.Logging;
using Npgsql;
using Warp.Core;

namespace Warp.Provider.PostgreSql;

// Medallion's concrete PostgresDistributedSynchronizationProvider uses PostgresAdvisoryLockKey,
// but the IDistributedLockProvider interface method CreateLock(string) wraps a string name
// into that key internally — so we store the reference as the interface type.
internal sealed class PostgresLockProvider : IWarpLockProvider
{
    private readonly IDistributedLockProvider _multiplexed;
    private readonly IDistributedLockProvider _dedicated;
    private readonly ILogger _logger;

    // Two Medallion providers over the same connection string, chosen per call by the timeout (#383).
    // A multiplexed acquire with a non-zero timeout first tries pg_try_advisory_lock on a pooled
    // connection; when the lock is busy it closes that connection and reopens it for a blocking
    // pg_advisory_lock. Under contention that is two lock calls and two pool returns, each return
    // paying the seven-statement reset (prepared statements, §2.18) — 17 statements per rate-limit
    // acquisition. The dedicated provider issues the blocking call once, on one connection: 9.
    // A zero-timeout acquire is a single pg_try_advisory_lock either way and keeps multiplexing, so
    // locks held across a handler (sagas, MessageRouter, server tasks) still share connections.
    // The lock itself is the same session-scoped advisory lock on the same key in both.
    public PostgresLockProvider(string connectionString, ILogger<PostgresLockProvider> logger)
    {
        _multiplexed = new PostgresDistributedSynchronizationProvider(connectionString);
        _dedicated = new PostgresDistributedSynchronizationProvider(connectionString, x => x.UseMultiplexing(false));
        _logger = logger;
    }

    // Data-source overload: lets callers using NpgsqlDataSource (e.g. Aspire's
    // AddAzureNpgsqlDataSource with Managed Identity / SSL) keep auth and encryption
    // settings centralised — otherwise a raw NpgsqlConnection(connectionString) skips
    // the periodic password provider and SSL config attached to the data source.
    // Medallion never multiplexes a data source, so both shapes are already the dedicated one.
    public PostgresLockProvider(NpgsqlDataSource dataSource, ILogger<PostgresLockProvider> logger)
    {
        _multiplexed = new PostgresDistributedSynchronizationProvider(dataSource);
        _dedicated = _multiplexed;
        _logger = logger;
    }

    public async Task<IAsyncDisposable?> TryAcquireAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        var @lock = (timeout == TimeSpan.Zero ? _multiplexed : _dedicated).CreateLock(name);

        // Releasing must never throw — a pooler in transaction mode makes pg_advisory_unlock
        // report "lock was not held", which would otherwise fail already-committed work.
        return SafeReleaseLockHandle.Wrap(await @lock.TryAcquireAsync(timeout, ct), name, _logger);
    }
}
