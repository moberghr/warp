using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Warp.Core;

namespace Warp.Provider.Sqlite;

internal sealed class SqliteServerContextConfigurator<TContext> : IWarpServerContextConfigurator
    where TContext : DbContext
{
    private readonly Lock _resolveLock = new();
    private string? _connectionString;

    // Only a FILE database: Warp's own contexts open their own connections, and a connection string that names
    // memory (or a context given an open in-memory connection) would give them a new, empty database of their own.
    // Such an application context, typically an application's own tests, keeps Warp's dashboard and admin services
    // on itself (WarpContextSelection).
    // EF1001: SqliteOptionsExtension is the only marker of a context configured with UseSqlite.
#pragma warning disable EF1001
    public bool Supports(DbContextOptions applicationOptions)
    {
        var sqlite = applicationOptions.Extensions
            .OfType<Microsoft.EntityFrameworkCore.Sqlite.Infrastructure.Internal.SqliteOptionsExtension>()
            .FirstOrDefault();
        if (sqlite is null)
        {
            return false;
        }

        return SqliteDatabaseFile.Resolve(sqlite.ConnectionString ?? sqlite.Connection?.ConnectionString) is not null;
    }
#pragma warning restore EF1001

    // Can run more than once, and from several threads while a server starts (whenever Warp's context options are built),
    // so the connection string is resolved once, under a lock, as the other providers do.
    public void Configure(DbContextOptionsBuilder optionsBuilder, IServiceProvider applicationServices)
    {
        lock (_resolveLock)
        {
            _connectionString ??= SqliteServiceConfiguration.ResolveConnectionString<TContext>(applicationServices);
        }

        // Warp's writers queue on the file's write gate instead of in Microsoft.Data.Sqlite's busy wait, which sleeps
        // the thread (SqliteWriteGate), and open one at a time per pool (SqlitePoolOpenInterceptor). The application's own
        // context gets the same interceptors through SqliteApplicationContextInterceptors.
        optionsBuilder.UseSqlite(_connectionString).AddInterceptors(SqliteWriteGateInterceptor.Instance, SqlitePoolOpenInterceptor.Instance);

        // Warp's tables keep their configured schema in the model, the default included, and SQLite ignores it as
        // documented, so EF's model validation would log one warning per Warp entity. Ignored here, for both of Warp's
        // contexts alike: they keep one options shape, rule 2.14. The application's context logs as it is configured.
        optionsBuilder.ConfigureWarnings(x => x.Ignore(SqliteEventId.SchemaConfiguredWarning));
    }
}
