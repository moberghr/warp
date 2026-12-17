using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Warp.Core;

namespace Warp.Provider.Sqlite;

// EF1001: SqliteOptionsExtension is the only marker of a context configured with UseSqlite, and the only place its open
// connection is kept.
#pragma warning disable EF1001
internal sealed class SqliteServerContextConfigurator<TContext> : IWarpServerContextConfigurator
    where TContext : DbContext
{
    private readonly Lock _resolveLock = new();
    private string? _connectionString;
    private DbConnection? _connection;
    private bool _resolved;

    // Any SQLite context. Another provider (EF in-memory in an application's tests) is not this provider's: Warp's
    // context then takes that provider's options from TContext (WarpContextOptions).
    public bool Supports(DbContextOptions applicationOptions) =>
        applicationOptions.Extensions.OfType<Microsoft.EntityFrameworkCore.Sqlite.Infrastructure.Internal.SqliteOptionsExtension>().Any();

    // Can run more than once, and from several threads while a server starts (whenever Warp's context options are built),
    // so the connection is resolved once, under a lock, as the other providers do.
    public void Configure(DbContextOptionsBuilder optionsBuilder, IServiceProvider applicationServices)
    {
        lock (_resolveLock)
        {
            if (!_resolved)
            {
                _connection = ApplicationConnectionOfAMemoryDatabase(applicationServices);
                _connectionString = _connection is null ? SqliteServiceConfiguration.ResolveConnectionString<TContext>(applicationServices) : null;
                if (_connectionString is not null && SqliteDatabaseFile.IsPrivateToItsConnection(_connectionString))
                {
                    // A server needs a file whatever the memory shape, and its hosted services lease this context while
                    // they are built, before SqliteDatabaseCheckService runs: give the server its own answer here.
                    if (applicationServices.GetService<IWarpServerPresence>() is not null)
                    {
                        throw SqliteDatabaseCheck.InMemoryServer();
                    }

                    throw new InvalidOperationException(
                        "Warp's context cannot share the application's SQLite database: its connection string opens a "
                        + "database private to one connection (in memory without a shared cache, or an empty Data Source), "
                        + "so Warp's connection would open a new, empty one. Configure the application's DbContext with "
                        + "UseSqlite(connection) on one open SqliteConnection that lives as long as the host, or with a "
                        + "named shared-cache database (Data Source=name;Mode=Memory;Cache=Shared) that one open connection "
                        + "keeps alive.");
                }

                _resolved = true;
            }
        }

        // Warp's writers queue on the file's write gate instead of in Microsoft.Data.Sqlite's busy wait, which sleeps
        // the thread (SqliteWriteGate), and on .NET 10 open one at a time per pool (SqlitePoolOpenInterceptor). The
        // application's own context gets the same interceptors through SqliteApplicationContextInterceptors. A database
        // with no file has no gate.
        var sqlite = _connection is null ? optionsBuilder.UseSqlite(_connectionString) : optionsBuilder.UseSqlite(_connection);
        sqlite.AddInterceptors(SqliteInterceptors.All);

        // Warp's tables keep their configured schema in the model, the default included, and SQLite ignores it as
        // documented, so EF's model validation would log one warning per Warp entity. Ignored here, for both of Warp's
        // contexts alike: they keep one options shape, rule 2.14. The application's context logs as it is configured.
        optionsBuilder.ConfigureWarnings(x => x.Ignore(SqliteEventId.SchemaConfiguredWarning));
    }

    // An application's tests that keep an in-memory database on one open connection (UseSqlite(connection)): a new
    // connection would open a new, empty database, so Warp's context uses that connection too. A file, or a named
    // shared-cache memory database (also one handed over as a connection), is opened by its connection string, so each
    // of Warp's leases has a connection of its own.
    private static DbConnection? ApplicationConnectionOfAMemoryDatabase(IServiceProvider applicationServices)
    {
        var connection = applicationServices.GetRequiredService<WarpDatabaseConnection<TContext>>().Options
            .FindExtension<Microsoft.EntityFrameworkCore.Sqlite.Infrastructure.Internal.SqliteOptionsExtension>()
            ?.Connection;

        return connection is not null && SqliteDatabaseFile.IsPrivateToItsConnection(connection.ConnectionString) ? connection : null;
    }
}
#pragma warning restore EF1001
