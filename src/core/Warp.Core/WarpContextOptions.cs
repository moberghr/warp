using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Warp.Core;

// Registration and options of Warp's own context (rule 2.14).
internal static class WarpContextOptions
{
    // Registers Warp's own context POOLED, with options built ONCE (EF's pooled factory: singleton options), not per
    // context: every claim, flush and server-task pass leases one, and building one per scope (EF's per-context
    // service scope, the service-provider cache lookup comparing every options extension) cost about 13 KB, the
    // largest single item the dispatcher allocated per job. A lease is returned when its scope ends, reset by EF
    // (change tracker cleared; QueryTrackingBehavior, AutoDetectChangesEnabled, AutoSavepointsEnabled and the
    // command timeout restored; the connection closed). Through the factory rather than AddDbContextPool so a scope
    // can hold two leases: the scoped TOwned (the server's, IWarpServerContext) and the dashboard's own
    // (IWarpContext), which never share a change tracker, a transaction or a command timeout. Idempotent: AddWarp
    // runs twice under AddWarpServer.
    public static void Register<TOwned>(IServiceCollection services, Action<IServiceProvider, DbContextOptionsBuilder> configure)
        where TOwned : DbContext
    {
        if (services.Any(x => x.ServiceType == typeof(IDbContextFactory<TOwned>)))
        {
            return;
        }

        // Snapshot the non-generic DbContextOptions forwarders present before the registration, so the one EF is
        // about to append can be identified (by reference) and removed.
        var forwardersBefore = services
            .Where(x => x.ServiceType == typeof(DbContextOptions))
            .ToList();

        services.AddPooledDbContextFactory<TOwned>(configure);

        // Disposed with the scope, which returns it to the pool.
        services.AddScoped(x => x.GetRequiredService<IDbContextFactory<TOwned>>().CreateDbContext());

        // EF also appends a non-generic DbContextOptions forwarder (plain Add, not TryAdd) carrying TOwned as its
        // ContextType. That enumeration — GetServices<DbContextOptions>().Select(o => o.ContextType) — is the only
        // vector EF's design-time tooling uses to discover this context (it's internal, open-generic, and outside
        // the user's startup assembly). Left in, `dotnet ef` counts the runtime-only context and demands --context.
        // Warp only ever resolves DbContextOptions<TOwned>, so dropping the forwarder leaves runtime untouched; the
        // user's own AddDbContext keeps its forwarder (→ TContext), the correct design-time target. No property
        // identifies a forwarder by its target context (the factory closure is opaque), so it is removed by
        // identity.
        var addedForwarder = services
            .Where(x => x.ServiceType == typeof(DbContextOptions))
            .Except(forwardersBefore)
            .Single();
        services.Remove(addedForwarder);
    }

    // The connection from the provider, Warp's save interceptor, the model inputs and the logging. Built once per
    // host (singleton options): a second options shape is a second cached EF service provider, and a process
    // building many hosts goes past EF's twenty.
    public static void Configure(
        DbContextOptionsBuilder options,
        IServiceProvider applicationServices,
        IWarpServerContextConfigurator? configurator,
        DbContextOptions applicationOptions,
        bool demoteCommandLogging)
    {
        UseDatabase(options, applicationServices, configurator, applicationOptions);
        options.AddWarpInterceptors();
        options.UseWarpServerModel(
            applicationServices.GetRequiredService<IOptions<WarpConfiguration>>().Value,
            applicationServices.GetRequiredService<IWarpServerModelNames>());

        // One ConfigureWarnings call rather than one per setting: each call clones EF's options extensions.
        options.ConfigureWarnings(x =>
        {
            // Keep Warp's own SQL out of the application's command logs: demote the command-executed event to
            // Debug (the application stays at Information). Opt back in with opt.EnableServerCommandLogging.
            if (demoteCommandLogging)
            {
                x.Log((RelationalEventId.CommandExecuted, LogLevel.Debug));
            }

            // The server's sweeps take a bounded slice with Take(batchSize) and no OrderBy, which EF warns about
            // on every execution — ExpirationCleanup alone runs nine of them per tick. Unordered is CORRECT for
            // these: "delete any N expired rows" has no meaningful order and the sweep repeats until the table
            // drains. EF offers no per-query suppression, so the suppression is scoped to Warp's own context.
            x.Ignore(CoreEventId.RowLimitingOperationWithoutOrderByWarning);
        });
    }

    // The provider's connection. When the registered provider does not run on TContext's database (an application's
    // tests swap TContext to EF in-memory or SQLite while Program.cs keeps UsePostgreSql, #359, or the process registers
    // no provider), Warp's context takes TContext's provider options (connection, open connection or in-memory store):
    // its own change tracker on the same store. TContext's interceptors, warnings and retry strategy stay TContext's.
    private static void UseDatabase(
        DbContextOptionsBuilder options,
        IServiceProvider applicationServices,
        IWarpServerContextConfigurator? configurator,
        DbContextOptions applicationOptions)
    {
        // Options with no provider are an application that picks it in OnConfiguring, which the registered options never
        // show: the provider package reads the connection from a live application context, so it opens Warp's context.
        var provider = applicationOptions.Extensions.SingleOrDefault(x => x.Info.IsDatabaseProvider);
        if (configurator is not null && (provider is null || configurator.Supports(applicationOptions)))
        {
            configurator.Configure(options, applicationServices);

            return;
        }

        if (provider is null)
        {
            throw new InvalidOperationException(
                "Warp's context has no database: the application's DbContext is registered without a database provider "
                + "and no Warp provider is registered. Call opt.UsePostgreSql(), opt.UseSqlServer() or opt.UseSqlite().");
        }

        // EF in-memory keeps a store per internal service provider unless the options name a root, and Warp's context has
        // its own service provider: without a shared root it would read and write an empty store of its own. EF's public
        // extension info tells both (no internal type): the provider by its debug-info keys, the root by its log fragment.
        // EF rewording either text fails WarpContextSelectionTests.WarpContext_NoProviderRegistered_ReadsWhatTheApplicationContextSaved / WarpContext_InMemoryWithoutARoot_ThrowsNamingTheRoot (both TFMs).
        var debugInfo = new Dictionary<string, string>(StringComparer.Ordinal);
        provider.Info.PopulateDebugInfo(debugInfo);
        if (debugInfo.Keys.Any(x => x.StartsWith("InMemoryDatabase:", StringComparison.Ordinal))
            && !provider.Info.LogFragment.Contains("DatabaseRoot=", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Warp's context cannot share an EF Core in-memory database without a root. Configure the application's "
                + "DbContext with UseInMemoryDatabase(name, root), where root is one InMemoryDatabaseRoot instance "
                + "(for example a static field, or a singleton registered for the test host).");
        }

        // The provider options carry the application's execution strategy (EnableRetryOnFailure): a retrying strategy
        // refuses the transactions Warp opens itself, so Warp's context keeps the provider's default.
        if (provider is RelationalOptionsExtension relational)
        {
            provider = relational.WithExecutionStrategyFactory(null);
        }

        ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(provider);
    }

    // The application's command timeout: the one setting of TContext's that the dashboard's lease of Warp's context
    // takes over (per lease, WarpContextHandle; the server's leases keep the provider default), so a host that raised
    // it for a large dashboard keeps it. A relational option with no effect on the model or the SQL. Null when
    // TContext sets none.
    public static int? CommandTimeoutOf(DbContextOptions applicationOptions) =>
        applicationOptions.Extensions
            .OfType<RelationalOptionsExtension>()
            .FirstOrDefault()
            ?.CommandTimeout;
}

// Whether Warp's own context logs its commands at Information. Registered by AddWarpServer from
// opt.EnableServerCommandLogging; absent in an AddWarp-only process, where Warp's SQL logs at Debug.
internal sealed class WarpCommandLogging
{
    public WarpCommandLogging(bool enabled)
    {
        Enabled = enabled;
    }

    public bool Enabled { get; }
}
