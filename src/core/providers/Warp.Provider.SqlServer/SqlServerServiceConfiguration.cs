using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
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
    private const string PoolBlockingPeriodKeyword = "Pool Blocking Period";
    private const string PoolBlockingPeriodSynonym = "PoolBlockingPeriod";
    private const string NamedConnectionSection = "ConnectionStrings:";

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

    /// <summary>
    /// The connection string Warp's own contexts open on: the DbContext's, with <c>Pool Blocking Period</c> set to
    /// <c>NeverBlock</c> unless the application's string sets that keyword itself. With SqlClient's default (outside
    /// Azure SQL), an open that failed puts the pool in a blocking period (five seconds, doubling on each further
    /// failure up to a minute) in which every open fails from cache with the same error, the database back or not; a job's finalizing write retried in that window fails each time,
    /// and the job is left <c>Processing</c> for stale recovery and runs again. Warp's writes retry a transient
    /// failure themselves (<c>FinalizingWriteRetry</c>), so each attempt should reach the database. Like the
    /// PostgreSQL server pool (rule 6.22), a different string is a pool of its own, apart from the application's.
    /// <para>
    /// A string that names one (<c>Name=ConnectionStrings:Warp</c>) is resolved as EF resolves it, from
    /// <paramref name="configuration"/>, and the keyword is added to what it names. A string this cannot read (a name
    /// with no configuration or no entry, a malformed string, a keyword SqlClient does not know) is returned as it is,
    /// so EF opens it, or refuses it, exactly as it did before.
    /// </para>
    /// </summary>
    internal static string BuildServerConnectionString(string connectionString, IConfiguration? configuration = null)
    {
        if (Parse(connectionString) is not { } given)
        {
            return connectionString;
        }

        if (NameIn(given) is { } name)
        {
            // As EF's NamedConnectionStringResolver: the key itself, then under ConnectionStrings.
            var named = configuration?[name] ?? configuration?[NamedConnectionSection + name];

            return named is null || Parse(named) is not { } resolved || NameIn(resolved) is not null
                ? connectionString
                : WithoutBlockingPeriod(named, resolved);
        }

        return WithoutBlockingPeriod(connectionString, given);
    }

    // SqlConnectionStringBuilder reports every keyword it knows as present, so read what the string itself says.
    private static string WithoutBlockingPeriod(string connectionString, DbConnectionStringBuilder given)
    {
        if (given.ContainsKey(PoolBlockingPeriodKeyword) || given.ContainsKey(PoolBlockingPeriodSynonym))
        {
            return connectionString;
        }

        try
        {
            return new SqlConnectionStringBuilder(connectionString)
            {
                PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock,
            }.ConnectionString;
        }
        catch (ArgumentException)
        {
            return connectionString;
        }
    }

    private static DbConnectionStringBuilder? Parse(string connectionString)
    {
        try
        {
            return new DbConnectionStringBuilder { ConnectionString = connectionString };
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // The configuration key a string names, when it is nothing but "Name=...", as EF reads it.
    private static string? NameIn(DbConnectionStringBuilder given) =>
        given.Count == 1 && given.TryGetValue("name", out var name) ? name as string : null;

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
            _connectionString ??= SqlServerServiceConfiguration.BuildServerConnectionString(
                SqlServerServiceConfiguration.ResolveConnectionString<TContext>(applicationServices),
                applicationServices.GetService<IConfiguration>());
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
