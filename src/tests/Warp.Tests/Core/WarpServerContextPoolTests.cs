using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Tests.TestData;
using Warp.Tests.TestData.Handlers;
using Warp.Worker;

namespace Warp.Tests.Core;

/// <summary>
/// The server context is pooled (each claim, completion flush, monitor tick and server-task pass leases one
/// from a fresh scope; building one per scope was the largest thing the dispatcher allocated per job). These
/// pin the two halves of that: a lease reuses the instance, and nothing a lease changes reaches the next one.
/// The worker sets per-lease state on these contexts (the dispatcher's no-tracking claim, MessageRouter's
/// AutoDetectChangesEnabled, the finalizing transactions' AutoSavepointsEnabled), so a pool that kept it
/// would hand a later lease a context that silently skips change detection or tracking.
/// </summary>
[Trait("Category", "NoDb")]
public class WarpServerContextPoolTests
{
    [TimedFact]
    public void ServerContext_LeasedAgainAfterItsScopeEnds_IsTheSamePooledInstance()
    {
        using var provider = BuildProvider();

        DbContext first;
        using (var scope = provider.CreateScope())
        {
            first = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        }

        using var next = provider.CreateScope();
        next.ServiceProvider.GetRequiredService<IWarpServerContext>().Context.ShouldBeSameAs(first);
    }

    [TimedFact]
    public void ServerContext_LeaseThatChangedPerLeaseSettings_HandsTheNextLeaseTheDefaults()
    {
        using var provider = BuildProvider();

        using (var scope = provider.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
            context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            context.ChangeTracker.AutoDetectChangesEnabled = false;
            context.Database.AutoSavepointsEnabled = false;
            context.Set<Job>().Attach(new Job { Id = Guid.NewGuid(), Type = "t", Queue = "default" });
        }

        using var next = provider.CreateScope();
        var leased = next.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

        leased.ChangeTracker.QueryTrackingBehavior.ShouldBe(QueryTrackingBehavior.TrackAll);
        leased.ChangeTracker.AutoDetectChangesEnabled.ShouldBeTrue();
        leased.Database.AutoSavepointsEnabled.ShouldBeTrue();
        leased.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [TimedFact]
    public void ServerContext_LeasedByAnotherScopeWhileItsScopeEnds_IsNeverHandedToTwoLeasesAtOnce()
    {
        // A scope that resolved IWarpServerContext must return its lease to the pool exactly once. Two DI registrations
        // handing out the context itself (the concrete type and IWarpServerContext) made the scope dispose it twice: the
        // first dispose returned it, and if another worker leased it before the second, the second returned it again
        // while that worker was using it, and the next lease got the same instance: two workers on one connection
        // ("A command is already in progress"), a claimed job lost in Processing until stale recovery. The scoped
        // InterleavingLease is disposed between the two (disposal runs in reverse resolution order), standing in for
        // that other worker deterministically.
        using var provider = BuildProvider(services => services.AddScoped<InterleavingLease>());

        InterleavingLease interleaving;
        using (var scope = provider.CreateScope())
        {
            _ = scope.ServiceProvider.GetRequiredService<WarpContext<TestContext>>();
            interleaving = scope.ServiceProvider.GetRequiredService<InterleavingLease>();
            _ = scope.ServiceProvider.GetRequiredService<IWarpServerContext>();
        }

        using var next = provider.CreateScope();
        var leased = next.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

        interleaving.Leased.ShouldNotBeNull();
        leased.ShouldNotBeSameAs(interleaving.Leased);
        interleaving.Dispose();
    }

    [TimedFact]
    public void ServerContext_TwoHostsInOneProcess_ShareEfsInternalServiceProvider()
    {
        // EF caches one internal service provider per distinct options shape, process-wide, and throws
        // ManyServiceProvidersCreatedWarning past twenty. A host process that builds many hosts (an
        // application's WebApplicationFactory tests) must not add one per host, or its own DbContext throws.
        using var first = BuildProvider();
        using var second = BuildProvider();

        using var firstScope = first.CreateScope();
        using var secondScope = second.CreateScope();
        var firstContext = firstScope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        var secondContext = secondScope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

        firstContext.GetService<IModelSource>().ShouldBeSameAs(secondContext.GetService<IModelSource>());
    }

    [TimedFact]
    public void ServerContextAndWarpContext_InOneHost_ShareOneModelAndEfsInternalServiceProvider()
    {
        // One context type (rule 2.14): the server's lease and the dashboard's are two instances from one pool, with
        // one model and one cached EF provider. Two types built a second model per process that used both.
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var server = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        var warp = scope.ServiceProvider.GetRequiredService<IDbContextFactory<WarpContext<TestContext>>>().CreateDbContext();

        server.GetService<IModelSource>().ShouldBeSameAs(warp.GetService<IModelSource>());
        warp.Model.ShouldBeSameAs(server.Model);
        warp.Dispose();
    }

    private static ServiceProvider BuildProvider(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseInMemoryDatabase($"pool-{Guid.NewGuid():N}"));
        services.AddSingleton(Mock.Of<IWarpSqlQueries<TestContext>>());
        services.AddSingleton(Mock.Of<IWarpLockProvider>());
        services.AddSingleton<IWarpServerContextConfigurator>(new InMemoryServerContextConfigurator());
        services.AddWarpServer<TestContext>();
        configure?.Invoke(services);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    // Leases the server context from a scope of its own when its own scope disposes it: another worker taking a lease
    // at that moment. Keeps the lease until the test disposes it.
    private sealed class InterleavingLease(IServiceScopeFactory scopes) : IDisposable
    {
        private IServiceScope? _scope;

        public DbContext? Leased { get; private set; }

        public void Dispose()
        {
            if (_scope != null)
            {
                _scope.Dispose();

                return;
            }

            _scope = scopes.CreateScope();
            Leased = _scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        }
    }

    private sealed class InMemoryServerContextConfigurator : IWarpServerContextConfigurator
    {
        private readonly string _database = $"pool-server-{Guid.NewGuid():N}";

        public void Configure(DbContextOptionsBuilder optionsBuilder, IServiceProvider applicationServices)
        {
            optionsBuilder.UseInMemoryDatabase(_database);
        }
    }
}
