using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Warp.Core;
using Warp.Core.Notifications;
using Warp.Tests.Helpers;

namespace Warp.Tests.Core;

// WarpDatabaseConnection is where every Warp component reads TContext's connection from. Its options
// must be the application's own, without Warp's interceptors: building those from a singleton factory
// is what made the push transport and the enqueue interceptor deadlock at startup (#322).
[Trait("Category", "NoDb")]
public class WarpDatabaseConnectionTests
{
    private const string ConnectionString = "Host=warp-connection-test;Database=warp;Username=u;Password=p";

    [TimedFact]
    public void ConnectionString_ContextConfiguredWithString_ReturnsIt()
    {
        using var provider = BuildProvider(services => services.AddWarp<TestContext>());

        provider.GetRequiredService<WarpDatabaseConnection<TestContext>>().ConnectionString.ShouldBe(ConnectionString);
    }

    [TimedFact]
    public void Options_AreTheApplicationsOwn_WithoutWarpInterceptors()
    {
        using var provider = BuildProvider(services => services.AddWarp<TestContext>());
        using var scope = provider.CreateScope();

        var stored = provider.GetRequiredService<WarpDatabaseConnection<TestContext>>().Options;
        var decorated = scope.ServiceProvider.GetRequiredService<DbContextOptions<TestContext>>();

        Interceptors(decorated).ShouldContain(x => x is EnqueueNotificationInterceptor<TestContext>);
        Interceptors(stored).ShouldNotContain(x => x is EnqueueNotificationInterceptor<TestContext>);
    }

    [TimedFact]
    public void Options_AddWarpCalledTwice_StillTheApplicationsOwn()
    {
        // AddWarpServer calls AddWarp again, which wraps the already-wrapped options factory.
        using var provider = BuildProvider(services =>
        {
            services.AddWarp<TestContext>();
            services.AddWarp<TestContext>();
        });

        var stored = provider.GetRequiredService<WarpDatabaseConnection<TestContext>>().Options;

        Interceptors(stored).ShouldNotContain(x => x is EnqueueNotificationInterceptor<TestContext>);
    }

    [TimedFact]
    public void ConnectionString_ReadTwice_IsTheSameInstance()
    {
        using var provider = BuildProvider(services => services.AddWarp<TestContext>());
        var connection = provider.GetRequiredService<WarpDatabaseConnection<TestContext>>();

        connection.ConnectionString.ShouldBeSameAs(connection.ConnectionString);
    }

    // A context configured with a data source (Aspire, managed identity, IAM tokens) has no connection
    // string in its options, so the string is read from a short-lived context instead. That fallback
    // once built the context on options whose scope had already been disposed and threw.
    [TimedFact]
    public async Task ConnectionString_ContextConfiguredWithDataSource_ReadsItFromAContext()
    {
        await using var dataSource = NpgsqlDataSource.Create("Host=warp-datasource-test;Database=warp;Username=u");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseNpgsql(dataSource).UseSnakeCaseNamingConvention().Uncached());
        services.AddWarp<TestContext>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var connection = provider.GetRequiredService<WarpDatabaseConnection<TestContext>>();

        // The premise of the test: the options themselves carry no connection string.
        connection.Options.Extensions.OfType<RelationalOptionsExtension>().Single().ConnectionString.ShouldBeNullOrEmpty();

        var resolved = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        resolved.Host.ShouldBe("warp-datasource-test");
        resolved.Database.ShouldBe("warp");
    }

    private static List<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor> Interceptors(DbContextOptions options) =>
        options.FindExtension<CoreOptionsExtension>()?.Interceptors?.ToList() ?? [];

    // Not cached: the application's own options, read back without Warp's additions, are a shape only this class
    // builds in the NoDb process (EfServiceProviderCaching).
    private static ServiceProvider BuildProvider(Action<IServiceCollection> addWarp)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseNpgsql(ConnectionString).UseSnakeCaseNamingConvention().Uncached());
        addWarp(services);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
