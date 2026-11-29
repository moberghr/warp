using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Queries;
using Warp.Core.Notifications;
using Warp.Worker;

namespace Warp.Provider.PostgreSql;

/// <summary>
/// Registers the PostgreSQL-specific provider services (row-lock SQL, exception classifier)
/// for Warp. Call <c>opt.UsePostgreSql()</c> inside the <c>AddWarp</c> or
/// <c>AddWarpServer</c> lambda to opt in.
/// </summary>
public static class PostgreSqlServiceConfiguration
{
    /// <summary>Suffix appended to <c>Application Name</c> for the advisory-lock pool — see <see cref="ResolveLockConnectionString{TContext}"/>.</summary>
    private const string LockApplicationName = "warp-locks";

    /// <summary>Suffix appended to <c>Application Name</c> for Warp's own server-context pool — see <see cref="BuildServerConnectionString"/>.</summary>
    private const string ServerApplicationName = "warp-server";

    /// <summary>Postgres stores <c>application_name</c> in a <c>NAMEDATALEN-1</c> field and truncates past it silently.</summary>
    private const int MaxApplicationNameLength = 63;

    /// <summary>
    /// Registers the PostgreSQL provider services for Warp — row-lock SQL, exception classifier,
    /// notification transport, lock and semaphore providers, and the server-context configurator.
    /// </summary>
    /// <typeparam name="TContext">The host's DbContext.</typeparam>
    /// <param name="builder">The Warp builder being configured.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IWarpBuilder<TContext> UsePostgreSql<TContext>(this IWarpBuilder<TContext> builder)
        where TContext : DbContext =>
        builder.UsePostgreSql(lockDataSource: null);

    /// <summary>
    /// Registers the PostgreSQL provider services for Warp, with a dedicated data source for
    /// advisory-lock sessions.
    /// </summary>
    /// <typeparam name="TContext">The host's DbContext.</typeparam>
    /// <param name="builder">The Warp builder being configured.</param>
    /// <param name="lockDataSource">
    /// Optional dedicated data source for advisory-lock sessions, so they get their own Npgsql pool
    /// (see <see cref="ResolveLockConnectionString{TContext}"/> for what that is worth and why).
    /// <para>
    /// Only needed when <typeparamref name="TContext"/> is registered with an
    /// <see cref="NpgsqlDataSource"/> — Aspire, Managed Identity, client certificates. On that path
    /// Warp cannot derive a second pool on its own: a data source's password provider, certificate
    /// callbacks, Negotiate options and enum/composite type mappings are write-only on
    /// <see cref="NpgsqlDataSourceBuilder"/> and unreadable from the built source, so forking one
    /// would silently drop the host's authentication. The host builds this one, so nothing is copied
    /// and nothing is lost. Configure it exactly as the DbContext's, then pass it here.
    /// </para>
    /// <para>
    /// Left null on the data-source path, locks keep sharing the DbContext's pool and its connections
    /// keep paying the seven-statement reset — measured at 17.00 statements per acquire/release
    /// against 11.00 with a pool of their own. Left null on the connection-string path it is simply
    /// unused: Warp derives the second pool there itself, losslessly, and this parameter is not needed.
    /// </para>
    /// </param>
    public static IWarpBuilder<TContext> UsePostgreSql<TContext>(this IWarpBuilder<TContext> builder, NpgsqlDataSource? lockDataSource)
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

            return new PostgresWarpSqlQueries<TContext>(names);
        });

        builder.Services.TryAddSingleton<IDatabaseExceptionClassifier, PostgresExceptionClassifier>();

        builder.Services.TryAddSingleton<IWarpNotificationTransportFactory>(sp =>
            new PostgresNotificationTransportFactory(ResolveDataSource<TContext>(sp)));

        builder.Services.TryAddSingleton<IWarpLockProvider>(sp => CreateLockProvider<TContext>(sp, lockDataSource));

        builder.Services.TryAddSingleton<IWarpSemaphoreProvider>(sp => CreateSemaphoreProvider<TContext>(sp, lockDataSource));

        // Points the Warp server context at the same database as TContext (data source if the user
        // registered one, else the connection string), inheriting auth/SSL settings.
        builder.Services.TryAddSingleton<IWarpServerContextConfigurator>(new PostgresServerContextConfigurator<TContext>());

        // A process refuses to start when Warp's time columns are not timestamp with time zone (legacy mode).
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, PostgresTimestampCheckService<TContext>>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, PostgresVersionCheckService<TContext>>());

        return builder;
    }

    /// <summary>
    /// Three sources for the lock connection, in precedence order: the host's dedicated lock data
    /// source, then <typeparamref name="TContext"/>'s own data source (shared pool — the path Warp
    /// cannot split for itself), then the derived lock connection string (its own pool).
    /// </summary>
    private static PostgresLockProvider CreateLockProvider<TContext>(IServiceProvider sp, NpgsqlDataSource? lockDataSource)
        where TContext : DbContext
    {
        var logger = sp.GetRequiredService<ILogger<PostgresLockProvider>>();

        if (lockDataSource is not null)
        {
            return new PostgresLockProvider(lockDataSource, logger);
        }

        if (ResolveDataSource<TContext>(sp) is { } contextDataSource)
        {
            return new PostgresLockProvider(contextDataSource, logger);
        }

        return new PostgresLockProvider(ResolveLockConnectionString<TContext>(sp), logger);
    }

    /// <summary>The semaphore half of <see cref="CreateLockProvider{TContext}"/> — same precedence, same reasons.</summary>
    private static PostgresSemaphoreProvider CreateSemaphoreProvider<TContext>(IServiceProvider sp, NpgsqlDataSource? lockDataSource)
        where TContext : DbContext
    {
        var logger = sp.GetRequiredService<ILogger<PostgresSemaphoreProvider>>();

        if (lockDataSource is not null)
        {
            return new PostgresSemaphoreProvider(lockDataSource, logger);
        }

        if (ResolveDataSource<TContext>(sp) is { } contextDataSource)
        {
            return new PostgresSemaphoreProvider(contextDataSource, logger);
        }

        return new PostgresSemaphoreProvider(ResolveLockConnectionString<TContext>(sp), logger);
    }

    /// <summary>
    /// The lock providers' connection string: <typeparamref name="TContext"/>'s, with
    /// <c>Application Name</c> suffixed so the advisory-lock sessions land in their own Npgsql pool.
    /// <para>
    /// This is a measured cost, not tidiness. Npgsql resets a pooled connection with one
    /// <c>DISCARD ALL</c>, but any connector carrying prepared statements must instead be reset with a
    /// seven-statement sequence (<c>CLOSE ALL</c>, <c>UNLISTEN *</c>, <c>SELECT pg_advisory_unlock_all()</c>,
    /// <c>RESET ALL</c>, <c>DISCARD TEMP</c>, <c>DISCARD SEQUENCES</c>,
    /// <c>SET SESSION AUTHORIZATION DEFAULT</c>), because <c>DISCARD ALL</c> would deallocate them.
    /// Medallion prepares its advisory-lock statements, and when it is handed the same connection
    /// string as the DbContext both share one pool — so its prepared connectors flip EVERY connection
    /// in the process, and ordinary EF round trips start paying the seven-statement reset too.
    /// Measured on the concurrency addon's no-contention arm: 5.41 resets per job at 7 statements each,
    /// ~38 statements per job of pure connection hygiene, with <c>DISCARD ALL</c> gone from the trace
    /// entirely. The lab's <c>lockprobe</c> arm isolates it — 17.00 statements per acquire/release
    /// against 11.00 with the pool split.
    /// </para>
    /// <para>
    /// The user's own <c>Application Name</c> is preserved and suffixed rather than replaced: hosts
    /// key monitoring and <c>pg_stat_activity</c> dashboards off it, and the suffix makes the lock
    /// sessions legible there rather than anonymous.
    /// </para>
    /// <para>
    /// <b>The data-source path is deliberately NOT split.</b> An <see cref="NpgsqlDataSource"/> carries
    /// host-owned authentication and encryption configuration (periodic password refresh, client
    /// certificates) that cannot be copied onto a forked data source, and silently dropping those to
    /// save statements would trade correctness for throughput. Hosts registering a data source keep
    /// the shared pool and the seven-statement reset. See §2.16.
    /// </para>
    /// <para>
    /// <b>Operational note — peak connection use RISES, it does not merely re-divide.</b> Measured on
    /// the contended mutex arm (8 groups, 16 workers): 30-31 peak backends on one pool, 46 on two, with
    /// per-pool maxima of 30 for the DbContext pool and 17 for the lock pool (sampled independently, so
    /// they need not sum to the overall peak). The DbContext pool's own peak does not
    /// fall, because each pool now sizes to its own demand independently — a connector idle in one
    /// cannot serve the other. So budget <c>peak(DbContext) + peak(locks)</c>, where the lock pool
    /// tends toward the worker count on a concurrency-heavy workload: it sizes to concurrent lock
    /// ATTEMPTS, not concurrent holds (17 here against only 8 holdable locks, because a rejected
    /// attempt opens a connection too, and Medallion allocates a fresh shareable connection whenever
    /// the multiplexed one cannot take an acquire instantly).
    /// </para>
    /// <para>
    /// Two pools therefore mean two <c>MaxPoolSize</c> ceilings AND a higher floor. The ceiling is
    /// inherited rather than capped — nothing measured justifies a particular number, and a cap set
    /// too low blocks lock acquisition rather than degrading it — so a host near its server's
    /// <c>max_connections</c> must raise it or lower <c>MaxPoolSize</c>, which applies to both pools.
    /// <c>MinPoolSize</c> is pinned to 0 below so at least the IDLE cost is not paid twice.
    /// </para>
    /// </summary>
    internal static string ResolveLockConnectionString<TContext>(IServiceProvider sp)
        where TContext : DbContext
        => BuildLockConnectionString(ResolveConnectionString<TContext>(sp));

    /// <summary>The pure half of <see cref="ResolveLockConnectionString{TContext}"/>: derives the lock
    /// pool's connection string from the DbContext's.</summary>
    internal static string BuildLockConnectionString(string connectionString)
    {
        var seed = new NpgsqlConnectionStringBuilder(connectionString);

        return new NpgsqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = SuffixApplicationName(seed.ApplicationName, LockApplicationName),

            // Explicitly 0, never the host's value. MinPoolSize is a per-pool floor, so inheriting a
            // pre-warmed DbContext pool's setting would hold that many idle connections a SECOND time
            // for locks that mostly need one. Npgsql's own default is 0; this only overrides a host
            // that set it.
            MinPoolSize = 0,
        }.ConnectionString;
    }

    /// <summary>
    /// Suffixes the host's <c>Application Name</c>, truncating the host's own portion when the result
    /// would not survive the server.
    /// <para>
    /// Postgres stores <c>application_name</c> in a <c>NAMEDATALEN-1</c> (63 byte) field and truncates
    /// silently past it. Appending to a name already near that length would drop the suffix server-side
    /// and the lock sessions would appear in <c>pg_stat_activity</c> under a string indistinguishable
    /// from the DbContext's — defeating the legibility the suffix exists for, and making an exact-match
    /// query for them find nothing. Client-side pool separation is unaffected either way (Npgsql keys
    /// the pool on the full connection string, not on what the server stored), so this is purely about
    /// what an operator sees.
    /// </para>
    /// </summary>
    private static string SuffixApplicationName(string? hostApplicationName, string poolName)
    {
        if (string.IsNullOrEmpty(hostApplicationName))
        {
            return poolName;
        }

        var suffix = $":{poolName}";
        var room = MaxApplicationNameLength - suffix.Length;
        var host = hostApplicationName.Length > room ? hostApplicationName[..room] : hostApplicationName;

        return host + suffix;
    }

    /// <summary>
    /// Warp's own pool for the server context (rule 6.22): the DbContext's connection string with
    /// <c>Application Name</c> suffixed <c>:warp-server</c> (part of Npgsql's pool key, so a separate
    /// pool) and <c>No Reset On Close</c>. Every server-task run, claim and completion opens a scope, and
    /// on the shared pool each of those checkouts cost a <c>DISCARD ALL</c>: about a third of an idle
    /// server's statements. Warp sets no session state on these connections (no <c>SET</c>, no temp
    /// tables, no prepared statements; advisory locks are transaction-scoped, and the session-scoped
    /// ones live in the lock pool), and Npgsql still rolls back a transaction left open on a returned
    /// connection, so the reset clears nothing. <c>MinPoolSize</c> is 0 for the same reason as the lock
    /// pool. Not applied to a host's own <c>NpgsqlDataSource</c>, which cannot be forked (rule 2.18).
    /// </summary>
    internal static string BuildServerConnectionString(string connectionString)
    {
        var seed = new NpgsqlConnectionStringBuilder(connectionString);

        return new NpgsqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = SuffixApplicationName(seed.ApplicationName, ServerApplicationName),
            NoResetOnClose = true,
            MinPoolSize = 0,
        }.ConnectionString;
    }

    // Read from the connection AddWarp stores, never by rebuilding TContext's options: those carry
    // Warp's interceptors, and building them from a singleton factory is how the push transport and
    // the enqueue interceptor ended up waiting on each other (#322).
    internal static string ResolveConnectionString<TContext>(IServiceProvider sp)
        where TContext : DbContext
        => sp.GetRequiredService<WarpDatabaseConnection<TContext>>().ConnectionString;

    // When the user registered the DbContext with UseNpgsql(NpgsqlDataSource) — e.g. via
    // Aspire's AddAzureNpgsqlDataSource, or any setup that needs Managed Identity tokens
    // or SSL settings attached to the data source — surface that data source so our lock,
    // semaphore, and notification connections inherit the same auth/encryption configuration
    // instead of being opened from a raw connection string that may be missing them.
    internal static NpgsqlDataSource? ResolveDataSource<TContext>(IServiceProvider sp)
        where TContext : DbContext
    {
        // The application's own options, stored once by AddWarp (see ResolveConnectionString).
        var dbOptions = sp.GetRequiredService<WarpDatabaseConnection<TContext>>().Options;

        // EF1001: NpgsqlOptionsExtension is in an Infrastructure.Internal namespace, but it's the
        // documented extension point exposing the DataSource bound to a DbContext — there is no
        // public alternative. Same pattern Aspire's Npgsql component uses to read this back.
#pragma warning disable EF1001
        var optionsDataSource = dbOptions.Extensions
            .OfType<NpgsqlOptionsExtension>()
            .FirstOrDefault()?.DataSource as NpgsqlDataSource;
#pragma warning restore EF1001

        // Prefer the data source EF actually uses for TContext (set only when the DbContext was configured
        // with UseNpgsql(dataSource)). When it's null — the DbContext was configured with a bare connection
        // string, or UseNpgsql() with the data source resolved from DI — fall back to a DI-registered
        // NpgsqlDataSource (Aspire's AddNpgsqlDataSource / AddAzureNpgsqlDataSource, or a manual
        // AddNpgsqlDataSource). This lets Warp's lock / semaphore / notification / server-context connections
        // inherit that data source's auth + SSL (RDS IAM tokens, Cloud SQL, client certs) instead of opening
        // from a raw connection string that lacks them. Without it, a DI-only data source was silently ignored.
        return optionsDataSource ?? sp.GetService<NpgsqlDataSource>();
    }
}

internal sealed class PostgresServerContextConfigurator<TContext> : IWarpServerContextConfigurator
    where TContext : DbContext
{
    private readonly Lock _resolveLock = new();
    private NpgsqlDataSource? _dataSource;
    private string? _connectionString;
    private bool _resolved;

    // The server context's options are Scoped (AddDbContext's (sp, options) overload registers them
    // that way), so this runs on EVERY scope that resolves IWarpServerContext — and resolving the
    // connection source creates a nested scope to read the user's DbContextOptions. ServerTaskLoop
    // opens a scope per bookkeeping call, once per tick, per server task, so that cost multiplies.
    // The source cannot change at runtime, so resolve it once (under a lock — server startup fires
    // many loops' first scopes concurrently, and a null data-source probe must cache too).
    // EF1001: NpgsqlOptionsExtension is the only marker of a context configured with UseNpgsql (see ResolveDataSource).
#pragma warning disable EF1001
    public bool Supports(DbContextOptions applicationOptions) =>
        applicationOptions.Extensions.OfType<NpgsqlOptionsExtension>().Any();
#pragma warning restore EF1001

    public void Configure(DbContextOptionsBuilder optionsBuilder, IServiceProvider applicationServices)
    {
        lock (_resolveLock)
        {
            if (!_resolved)
            {
                _dataSource = PostgreSqlServiceConfiguration.ResolveDataSource<TContext>(applicationServices);
                if (_dataSource is null)
                {
                    _connectionString = PostgreSqlServiceConfiguration.BuildServerConnectionString(
                        PostgreSqlServiceConfiguration.ResolveConnectionString<TContext>(applicationServices));
                }

                _resolved = true;
            }
        }

        if (_dataSource is not null)
        {
            optionsBuilder.UseNpgsql(_dataSource, ConfigureNpgsql);

            return;
        }

        optionsBuilder.UseNpgsql(_connectionString, ConfigureNpgsql);
    }

    // Npgsql's EF provider 11 generates SQL for PostgreSQL 16 unless told otherwise; 10 assumed 14. Warp's own
    // contexts keep 14 so their SQL is the same under both target frameworks and runs on every version
    // PostgresVersionCheck accepts (13 and later). The application's own context keeps its own setting.
    private static void ConfigureNpgsql(Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.NpgsqlDbContextOptionsBuilder options)
    {
#if NET11_0_OR_GREATER
        options.SetPostgresVersion(14, 0);
#endif
    }
}
