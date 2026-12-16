using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;

namespace Warp.Provider.Sqlite;

// Runs SqliteDatabaseCheck when the host starts, in every process that registered the provider.
//
// What decides between "refuse" and "stand down" for a database with no file is whether a Warp server is
// registered (IWarpServerPresence, as the other providers' checks). A server refuses: its workers and server tasks
// would each open an empty database of their own. A process without one (AddWarp only) is the application-test
// case: it publishes on its own in-memory context, Warp's context shares that database (an open connection, or the
// named shared-cache memory database, SqliteServerContextConfigurator), and nothing else is checked.
//
// A file database gets every check, server or not: a publisher writes the rows the servers read. A context on
// another provider (EF in-memory in an application's tests) has no SQLite database to ask, so the check stands down.
// With RequireDatabaseAtStartup off, a file that cannot be opened yet defers the database check through the startup
// gate, and the server registration waits for it.
internal sealed class SqliteDatabaseCheckService<TContext> : IHostedService
    where TContext : DbContext
{
    private readonly WarpDatabaseConnection<TContext> _connection;
    private readonly IEnumerable<IWarpServerPresence> _servers;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SqliteDatabaseCheckService<TContext>> _logger;
    private readonly WarpStartupGate _gate;

    public SqliteDatabaseCheckService(
        WarpDatabaseConnection<TContext> connection,
        IEnumerable<IWarpServerPresence> servers,
        IServiceScopeFactory scopes,
        ILogger<SqliteDatabaseCheckService<TContext>> logger,
        WarpStartupGate gate)
    {
        _connection = connection;
        _servers = servers;
        _scopes = scopes;
        _logger = logger;
        _gate = gate;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using (var scope = _scopes.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<TContext>().Database;
            if (!database.IsSqlite())
            {
                _logger.LogDebug(
                    "Skipping Warp's SQLite database check for {Context}: its provider is {Provider}, not SQLite.",
                    typeof(TContext).Name,
                    database.ProviderName);

                return;
            }
        }

        var connectionString = _connection.ConnectionString;
        var file = SqliteDatabaseFile.Resolve(connectionString);
        if (file is null)
        {
            if (_servers.Any())
            {
                throw SqliteDatabaseCheck.InMemoryServer();
            }

            _logger.LogDebug(
                "{Context} is on an in-memory SQLite database and no Warp server is registered; Warp's services use the application's context.",
                typeof(TContext).Name);

            return;
        }

        if (_servers.Any() && SqliteDatabaseFile.IsReadOnly(connectionString))
        {
            throw SqliteDatabaseCheck.ReadOnlyServer(file);
        }

        WarnOnNetworkShare(file, "database file");

        // Resolved only now: the lock source reads the connection string, which a context on another provider has none of.
        await using (var scope = _scopes.CreateAsyncScope())
        {
            if (scope.ServiceProvider.GetRequiredService<SqliteLockSource>().Directory is { } lockDirectory)
            {
                WarnOnNetworkShare(lockDirectory, "lock directory");
            }
        }

        await _gate.RunCheckAsync(
            "SQLite database check",
            x => SqliteDatabaseCheck.EnsureAsync(connectionString, file, x),
            _logger,
            cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => _gate.StopAsync();

    // A warning, not a refusal: only a UNC path is recognised, and a share on one host is not always another host's. SQLite's
    // own locking, and the lock files', are not safe on network file systems (website/docs/operations/sqlite.md).
    private void WarnOnNetworkShare(string path, string what)
    {
        if (SqliteDatabaseFile.IsUncPath(path))
        {
            _logger.LogWarning(
                "Warp's SQLite {What} '{Path}' is on a network share. SQLite's locking and Warp's lock files are not safe on network file systems; put the database and its lock directory on a local disk.",
                what,
                path);
        }
    }
}
