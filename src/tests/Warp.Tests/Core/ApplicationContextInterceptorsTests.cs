using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Provider.PostgreSql;
using Warp.Provider.Sqlite;
using Warp.Provider.SqlServer;
using Warp.Worker;

namespace Warp.Tests.Core;

// IWarpApplicationContextInterceptors: a provider's interceptors on the application's context. A provider that
// registers none leaves the application's options exactly as they were (Warp's two interceptors, the application's
// own extensions); the SQLite provider adds its write gate once, even under AddWarpServer, which wraps the options
// factory twice.
[Trait("Category", "NoDb")]
public sealed class ApplicationContextInterceptorsTests
{
    [TimedTheory]
    [InlineData("PostgreSql", false)]
    [InlineData("PostgreSql", true)]
    [InlineData("SqlServer", false)]
    [InlineData("SqlServer", true)]
    public void DbContextOptions_ProviderWithoutApplicationInterceptors_KeepsOnlyWarpsOwn(string provider, bool server)
    {
        using var services = Build(provider, server);
        using var scope = services.CreateScope();

        var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<TestContext>>();

        scope.ServiceProvider.GetServices<IWarpApplicationContextInterceptors>().ShouldBeEmpty();
        options.FindExtension<CoreOptionsExtension>()!.Interceptors!.Select(x => x.GetType().Name)
            .ShouldBe(["SaveChangesConcurrencyTokenInterceptor", "EnqueueNotificationInterceptor`1"]);
        options.Extensions.Select(x => x.GetType()).ShouldBe(Configure(provider, new DbContextOptionsBuilder<TestContext>()).Options.Extensions.Select(x => x.GetType()), ignoreOrder: true);
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void DbContextOptions_UseSqlite_AddsTheWriteGateOnce(bool server)
    {
        using var services = Build("Sqlite", server);
        using var scope = services.CreateScope();

        var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<TestContext>>();

        options.FindExtension<CoreOptionsExtension>()!.Interceptors!.Count(x => ReferenceEquals(x, SqliteWriteGateInterceptor.Instance)).ShouldBe(1);
    }

    private static ServiceProvider Build(string provider, bool server)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => Configure(provider, x));
        if (server)
        {
            services.AddWarpServer<TestContext>(x => UseProvider(provider, x));
        }
        else
        {
            services.AddWarp<TestContext>(x => UseProvider(provider, x));
        }

        return services.BuildServiceProvider();
    }

    private static DbContextOptionsBuilder Configure(string provider, DbContextOptionsBuilder builder) => provider switch
    {
        "PostgreSql" => builder.UseNpgsql("Host=localhost;Database=never-opened"),
        "SqlServer" => builder.UseSqlServer("Server=localhost;Database=never-opened"),
        _ => builder.UseSqlite("Data Source=never-opened.db"),
    };

    private static void UseProvider(string provider, IWarpBuilder<TestContext> builder)
    {
        if (string.Equals(provider, "PostgreSql", StringComparison.Ordinal))
        {
            builder.UsePostgreSql();
            return;
        }

        if (string.Equals(provider, "SqlServer", StringComparison.Ordinal))
        {
            builder.UseSqlServer();
            return;
        }

        builder.UseSqlite();
    }
}
