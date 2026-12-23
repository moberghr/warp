using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Queries;
using Warp.Worker;

namespace Warp.Tests.Worker;

/// <summary>
/// Rejects a <c>MaxJobRecoveries</c> below 1 (#577): null is no limit, and never restarting a stale job is
/// <c>RestartStaleJobsByDefault = false</c>.
/// </summary>
[Trait("Category", "NoDb")]
public class MaxJobRecoveriesValidationTests
{
    [TimedTheory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AddWarpServer_WithMaxJobRecoveriesBelowOne_ThrowsNamingTheAlternatives(int maxJobRecoveries)
    {
        var services = new ServiceCollection();
        RegisterMinimalDependencies(services);

        var ex = Should.Throw<InvalidOperationException>(() =>
            services.AddWarpServer<TestContext>(opt => opt.MaxJobRecoveries = maxJobRecoveries));

        ex.Message.ShouldContain("MaxJobRecoveries");
        ex.Message.ShouldContain("null for no limit");
        ex.Message.ShouldContain("RestartStaleJobsByDefault");
    }

    [TimedTheory]
    [InlineData(1)]
    [InlineData(null)]
    public void AddWarpServer_WithMaxJobRecoveriesOfOneOrNull_DoesNotThrow(int? maxJobRecoveries)
    {
        var services = new ServiceCollection();
        RegisterMinimalDependencies(services);

        Should.NotThrow(() => services.AddWarpServer<TestContext>(opt => opt.MaxJobRecoveries = maxJobRecoveries));
    }

    [TimedFact]
    public void AddWarpServer_MaxJobRecoveriesNotSet_LimitsRecoveryToThree()
    {
        var services = new ServiceCollection();
        RegisterMinimalDependencies(services);

        services.AddWarpServer<TestContext>(_ => { });

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<WarpServerConfiguration>>().Value.MaxJobRecoveries.ShouldBe(3);
    }

    private static void RegisterMinimalDependencies(IServiceCollection services)
    {
        services.AddLogging();
        services.AddDbContext<TestContext>(o => o.UseInMemoryDatabase($"recoveries-{Guid.NewGuid():N}"));
        services.AddSingleton(Mock.Of<IWarpSqlQueries<TestContext>>());
        services.AddSingleton(Mock.Of<IWarpLockProvider>());
        services.AddSingleton<IWarpServerContextConfigurator>(new InMemoryServerContextConfigurator());
    }

    private sealed class InMemoryServerContextConfigurator : IWarpServerContextConfigurator
    {
        private readonly string _database = $"recoveries-server-{Guid.NewGuid():N}";

        public void Configure(DbContextOptionsBuilder optionsBuilder, IServiceProvider applicationServices)
        {
            optionsBuilder.UseInMemoryDatabase(_database);
        }
    }
}
