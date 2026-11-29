using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Queries;
using Warp.Core.Notifications;
using Warp.Worker;

namespace Warp.Provider.SqlServer;

/// <summary>
/// Registers the SQL Server-specific provider services (row-lock SQL, exception classifier)
/// for Warp. Call <c>opt.UseSqlServer()</c> inside the <c>AddWarp</c> or
/// <c>AddWarpServer</c> lambda to opt in.
/// </summary>
public static class SqlServerServiceConfiguration
{
    public static IWarpBuilder<TContext> UseSqlServer<TContext>(this IWarpBuilder<TContext> builder)
        where TContext : DbContext
    {
        builder.Services.TryAddSingleton<IWarpSqlQueries<TContext>>(sp =>
        {
            using var scope = sp.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<TContext>();

            // Propagate the configured lease TTL so the heartbeat SQL renewal window matches
            // what SingletonServiceStrategy uses when it first acquires the lease.
            var workerConfig = sp.GetService<IOptions<WarpServerConfiguration>>();
            var leaseTtl = workerConfig?.Value.BackgroundServiceLeaseTtl ?? WarpServerConfiguration.DefaultBackgroundServiceLeaseTtl;
            var names = WarpJobTableNames.FromModel(context.Model, (int)leaseTtl.TotalSeconds);

            return new SqlServerWarpSqlQueries<TContext>(names);
        });

        builder.Services.TryAddSingleton<IDatabaseExceptionClassifier, SqlServerExceptionClassifier>();
        builder.Services.TryAddSingleton<IWarpNotificationTransportFactory, SqlServerNotificationTransportFactory>();

        builder.Services.TryAddSingleton<IWarpLockProvider>(sp =>
            new SqlServerLockProvider(
                ResolveConnectionString<TContext>(sp),
                sp.GetRequiredService<ILogger<SqlServerLockProvider>>()));

        builder.Services.TryAddSingleton<IWarpSemaphoreProvider>(sp =>
            new SqlServerSemaphoreProvider(
                ResolveConnectionString<TContext>(sp),
                sp.GetRequiredService<ILogger<SqlServerSemaphoreProvider>>()));

        // A server refuses to start on a database below the compatibility level its statements need.
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, SqlServerCompatibilityCheckService<TContext>>());

        // Points the Warp server context at the same database as TContext.
        builder.Services.TryAddSingleton<IWarpServerContextConfigurator>(new SqlServerServerContextConfigurator<TContext>());

        return builder;
    }

    // Read from the connection AddWarp stores, never by rebuilding TContext's options (#322).
    internal static string ResolveConnectionString<TContext>(IServiceProvider sp)
        where TContext : DbContext
        => sp.GetRequiredService<WarpDatabaseConnection<TContext>>().ConnectionString;
}

internal sealed class SqlServerServerContextConfigurator<TContext> : IWarpServerContextConfigurator
    where TContext : DbContext
{
    private readonly Lock _resolveLock = new();
    private string? _connectionString;

    // The server context's options are Scoped (AddDbContext's (sp, options) overload registers them
    // that way), so this runs on EVERY scope that resolves IWarpServerContext — and resolving the
    // connection string creates a nested scope to read the user's DbContextOptions. ServerTaskLoop
    // opens a scope per bookkeeping call, once per tick, per server task, so that cost multiplies.
    // The string cannot change at runtime, so resolve it once (under a lock — server startup fires
    // many loops' first scopes concurrently).
    // EF1001: SqlServerOptionsExtension is the only marker of a context configured with UseSqlServer.
#pragma warning disable EF1001
    public bool Supports(DbContextOptions applicationOptions) =>
        applicationOptions.Extensions.OfType<Microsoft.EntityFrameworkCore.SqlServer.Infrastructure.Internal.SqlServerOptionsExtension>().Any();
#pragma warning restore EF1001

    public void Configure(DbContextOptionsBuilder optionsBuilder, IServiceProvider applicationServices)
    {
        lock (_resolveLock)
        {
            _connectionString ??= SqlServerServiceConfiguration.ResolveConnectionString<TContext>(applicationServices);
        }

#if NET11_0_OR_GREATER
        // EF Core 11 translates for compatibility level 160 unless told otherwise; EF Core 10 assumed 150. Warp's own
        // contexts keep 150 so their SQL is the same under both target frameworks and runs on any database Warp
        // accepts (SqlServerCompatibilityCheck asks for 130). The application's own context keeps its own setting.
        optionsBuilder.UseSqlServer(_connectionString, x => x.UseCompatibilityLevel(150));
#else
        optionsBuilder.UseSqlServer(_connectionString);
#endif
    }
}
