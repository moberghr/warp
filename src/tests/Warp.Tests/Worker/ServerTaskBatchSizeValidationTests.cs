using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Queries;
using Warp.Worker;

namespace Warp.Tests.Worker;

/// <summary>
/// Rejects a <c>ServerTaskBatchSize</c> below 1. It is the limit of every bounded server-task pass: zero
/// leaves scheduled jobs Scheduled and messages unrouted for good with nothing in the log, and a negative
/// value is "no limit" on SQLite but an error on PostgreSQL and SQL Server.
/// </summary>
[Trait("Category", "NoDb")]
public class ServerTaskBatchSizeValidationTests
{
    [TimedTheory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AddWarpServer_WithServerTaskBatchSizeBelowOne_Throws(int batchSize)
    {
        var services = new ServiceCollection();
        RegisterMinimalDependencies(services);

        var ex = Should.Throw<InvalidOperationException>(() =>
            services.AddWarpServer<TestContext>(opt => opt.ServerTaskBatchSize = batchSize));

        ex.Message.ShouldContain("ServerTaskBatchSize");
    }

    [TimedFact]
    public void AddWarpServer_WithServerTaskBatchSizeOfOne_DoesNotThrow()
    {
        var services = new ServiceCollection();
        RegisterMinimalDependencies(services);

        Should.NotThrow(() => services.AddWarpServer<TestContext>(opt => opt.ServerTaskBatchSize = 1));
    }

    private static void RegisterMinimalDependencies(IServiceCollection services)
    {
        services.AddLogging();
        services.AddDbContext<TestContext>(o => o.UseInMemoryDatabase($"batch-{Guid.NewGuid():N}"));
        services.AddSingleton(Mock.Of<IWarpSqlQueries<TestContext>>());
        services.AddSingleton(Mock.Of<IWarpLockProvider>());
        services.AddSingleton<IWarpServerContextConfigurator>(new InMemoryServerContextConfigurator());
    }

    private sealed class InMemoryServerContextConfigurator : IWarpServerContextConfigurator
    {
        private readonly string _database = $"batch-server-{Guid.NewGuid():N}";

        public void Configure(DbContextOptionsBuilder optionsBuilder, IServiceProvider applicationServices)
        {
            optionsBuilder.UseInMemoryDatabase(_database);
        }
    }
}
