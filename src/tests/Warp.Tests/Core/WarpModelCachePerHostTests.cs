using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Entities;
using Warp.Provider.PostgreSql;
using Warp.Worker;

namespace Warp.Tests.Core;

/// <summary>
/// Two Warp hosts in one process on the same application context type, each with its own schema. EF caches a
/// model per context type unless the model cache key says otherwise, so Warp's own contexts must key their model
/// by what it is built from. Model-build only (no connection), so NoDb.
/// </summary>
[Trait("Category", "NoDb")]
public sealed class WarpModelCachePerHostTests
{
    private const string Unreachable = "Host=unreachable.invalid;Database=app;Timeout=1";

    // The application keys its own model by schema (EF's documented pattern for a schema per tenant); Warp's
    // contexts must follow it rather than serve the first host's model to the second.
    [TimedFact]
    public void WarpContexts_TwoHostsWithTheirOwnSchema_EachMapsJobToItsOwnSchema()
    {
        using var first = Host<TenantContext>("tenant_a", keysItsOwnModel: true);
        using var second = Host<TenantContext>("tenant_b", keysItsOwnModel: true);

        Schemas(first).ShouldBe(("tenant_a", "tenant_a", "tenant_a"));
        Schemas(second).ShouldBe(("tenant_b", "tenant_b", "tenant_b"));
    }

    // The application context leaves the Warp model to Warp (no ApplyWarpModel of its own), so its schema is
    // the configured one.
    [TimedFact]
    public void ApplicationContext_TwoHostsWithTheirOwnConfiguredSchema_EachMapsJobToItsOwnSchema()
    {
        using var first = Host<PlainContext>("plain_a", keysItsOwnModel: false);
        using var second = Host<PlainContext>("plain_b", keysItsOwnModel: false);

        Schemas(first).ShouldBe(("plain_a", "plain_a", "plain_a"));
        Schemas(second).ShouldBe(("plain_b", "plain_b", "plain_b"));
    }

    // Options built outside an AddWarp provider (a design-time factory, a context constructed by hand) carry no
    // host inputs to key by: the key is the context type alone, as EF's own, and asking for it does not throw.
    [TimedFact]
    public void Create_ContextOutsideAWarpHost_KeysByTheContextTypeAlone()
    {
        var factory = new WarpModelCacheKeyFactory();
        using var first = new DesignTimeContext(DesignTimeOptions());
        using var second = new DesignTimeContext(DesignTimeOptions());

        factory.Create(first, designTime: false).ShouldBe(factory.Create(second, designTime: false));
        factory.Create(first, designTime: false).ShouldNotBe(factory.Create(first, designTime: true));
    }

    private static ServiceProvider Host<TContext>(string schema, bool keysItsOwnModel)
        where TContext : DbContext
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new TenantSchema(schema));
        services.AddDbContext<TContext>(x =>
        {
            // snake_case like the suite's other Npgsql hosts: EF caches an internal service provider per options shape
            // and throws past twenty in one test process.
            x.UseNpgsql(Unreachable).UseSnakeCaseNamingConvention();
            if (keysItsOwnModel)
            {
                // The application's own key factory is an options shape no other test has: kept out of EF's
                // process-wide provider cache (it is at twenty in the NoDb run), so this test adds no cached provider.
                // Only the application context is affected; Warp's contexts, under test here, keep the shared shape.
                x.ReplaceService<IModelCacheKeyFactory, TenantModelCacheKeyFactory>()
                    .EnableServiceProviderCaching(false)
                    .ConfigureWarnings(y => y.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            }
        });
        services.AddWarp<TContext>(x =>
        {
            x.UsePostgreSql();
            x.Schema = schema;
        });
        services.AddWarpServer<TContext>();

        return services.BuildServiceProvider();
    }

    private static (string? Application, string? Warp, string? Server) Schemas(ServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;
        var application = services.GetServices<DbContextOptions>().Single().ContextType;

        return (
            JobSchema((DbContext)services.GetRequiredService(application)),
            JobSchema((DbContext)services.GetRequiredService(typeof(WarpContext<>).MakeGenericType(application))),
            JobSchema(services.GetRequiredService<IWarpServerContext>().Context));
    }

    // The suite's bare Npgsql + snake_case shape (no Warp wrap), so no new EF internal service provider.
    private static DbContextOptions<DesignTimeContext> DesignTimeOptions()
    {
        return new DbContextOptionsBuilder<DesignTimeContext>()
            .UseNpgsql(Unreachable)
            .UseSnakeCaseNamingConvention()
            .Options;
    }

    private static string? JobSchema(DbContext context) => context.Model.FindEntityType(typeof(Job))!.GetSchema();

    internal sealed record TenantSchema(string Name);

    private sealed class TenantModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (context.GetType(), ((TenantContext)context).Schema, designTime);
    }

    internal sealed class TenantContext : DbContext
    {
        public TenantContext(DbContextOptions<TenantContext> options, TenantSchema schema)
            : base(options)
        {
            Schema = schema.Name;
        }

        public string Schema { get; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyWarpModel(Schema);
        }
    }

    internal sealed class DesignTimeContext : DbContext
    {
        public DesignTimeContext(DbContextOptions<DesignTimeContext> options)
            : base(options)
        {
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyWarpModel("design_time");
        }
    }

    internal sealed class PlainContext : DbContext
    {
        public PlainContext(DbContextOptions<PlainContext> options)
            : base(options)
        {
        }
    }
}
