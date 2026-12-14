using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Queries;
using Warp.Worker;

namespace Warp.Provider.Sqlite;

/// <summary>
/// Registers the SQLite provider services for Warp: the job and row SQL, the exception classifier, the file-based
/// lock and semaphore providers, Warp's own contexts on the same database file, and a startup check. Call
/// <c>opt.UseSqlite()</c> inside the <c>AddWarp</c> or <c>AddWarpServer</c> lambda. <c>opt.Schema</c> may keep its default:
/// SQLite has no schemas, and EF Core's SQLite provider leaves the schema out of the tables and statements.
/// <para>
/// For one host: any number of Warp processes may share one database file, on one machine. SQLite has no
/// cross-process notification, so <c>UseDatabasePush()</c> is not available; a job enqueued by another process is
/// seen at the worker's next poll.
/// </para>
/// </summary>
public static class SqliteServiceConfiguration
{
    /// <summary>
    /// Registers the SQLite provider services for Warp, with lock files beside the database file.
    /// </summary>
    /// <typeparam name="TContext">The host's DbContext, configured with EF Core's <c>UseSqlite</c>.</typeparam>
    /// <param name="builder">The Warp builder being configured.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IWarpBuilder<TContext> UseSqlite<TContext>(this IWarpBuilder<TContext> builder)
        where TContext : DbContext =>
        builder.UseSqlite(_ => { });

    /// <summary>
    /// Registers the SQLite provider services for Warp.
    /// </summary>
    /// <typeparam name="TContext">The host's DbContext, configured with EF Core's <c>UseSqlite</c>.</typeparam>
    /// <param name="builder">The Warp builder being configured.</param>
    /// <param name="configure">Sets the provider's options (<see cref="WarpSqliteOptions.LockDirectory"/>).</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IWarpBuilder<TContext> UseSqlite<TContext>(this IWarpBuilder<TContext> builder, Action<WarpSqliteOptions> configure)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new WarpSqliteOptions();
        configure(options);

        builder.Services.TryAddSingleton<IWarpSqlQueries<TContext>>(sp =>
        {
            using var scope = sp.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<TContext>();

            // Propagate the configured lease TTL so the heartbeat's renewal window matches
            // what SingletonServiceStrategy uses when it first acquires the lease.
            var workerConfig = sp.GetService<IOptions<WarpServerConfiguration>>();
            var leaseTtl = workerConfig?.Value.BackgroundServiceLeaseTtl ?? WarpServerConfiguration.DefaultBackgroundServiceLeaseTtl;
            var names = WarpJobTableNames.FromModel(context.Model, (int)leaseTtl.TotalSeconds);

            return new SqliteWarpSqlQueries<TContext>(names);
        });

        builder.Services.TryAddSingleton<IDatabaseExceptionClassifier, SqliteExceptionClassifier>();

        // No IWarpNotificationTransportFactory: SQLite has no cross-process notification.

        // One lock source for both providers, so the lock directory is resolved once.
        builder.Services.TryAddSingleton(sp => new SqliteLockSource(ResolveLockDirectory(ResolveConnectionString<TContext>(sp), options)));

        builder.Services.TryAddSingleton<IWarpLockProvider>(sp =>
            new SqliteLockProvider(
                sp.GetRequiredService<SqliteLockSource>(),
                sp.GetRequiredService<ILogger<SqliteLockProvider>>()));

        builder.Services.TryAddSingleton<IWarpSemaphoreProvider>(sp =>
            new SqliteSemaphoreProvider(
                sp.GetRequiredService<SqliteLockSource>(),
                sp.GetRequiredService<ILogger<SqliteSemaphoreProvider>>()));

        // Refuses to start on a database the provider cannot run on (in memory with a server, not WAL, an old
        // library).
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SqliteDatabaseCheckService<TContext>>());

        // The application's own context behind the same write gate as Warp's (the interceptor stands down on a context
        // that is not SQLite or has no file). A shared instance: nothing is resolved while TContext's options are built.
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IWarpApplicationContextInterceptors, SqliteApplicationContextInterceptors>());

        // Points Warp's own contexts at the same database file as TContext.
        builder.Services.TryAddSingleton<IWarpServerContextConfigurator>(new SqliteServerContextConfigurator<TContext>());

        return builder;
    }

    // Read from the connection AddWarp stores, never by rebuilding TContext's options (#322).
    internal static string ResolveConnectionString<TContext>(IServiceProvider sp)
        where TContext : DbContext
        => sp.GetRequiredService<WarpDatabaseConnection<TContext>>().ConnectionString;

    // The configured directory, else the database file's path + ".warp-locks", else null: a database with no file is
    // private to this process, and its locks are taken in the process (SqliteLockSource).
    internal static string? ResolveLockDirectory(string connectionString, WarpSqliteOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.LockDirectory))
        {
            return Path.GetFullPath(options.LockDirectory);
        }

        var file = SqliteDatabaseFile.Resolve(connectionString);

        return file is null ? null : file + SqliteDatabaseFile.LockDirectorySuffix;
    }
}
