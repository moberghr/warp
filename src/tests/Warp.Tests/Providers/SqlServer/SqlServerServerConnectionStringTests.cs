using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Provider.SqlServer;
using Warp.Worker;

namespace Warp.Tests.Providers.SqlServer;

/// <summary>
/// Warp's own SQL Server contexts open without SqlClient's pool blocking period. With the default, an open that
/// failed during an outage makes every later open fail from cache for seconds after the database is back, so a
/// job's retried finalizing write failed each time and the job ran again after stale recovery. Nothing else
/// shows which string the server context opens on.
/// </summary>
[Trait("Category", "NoDb")]
public class SqlServerServerConnectionStringTests
{
    private const string BaseConnectionString = "Server=unreachable.invalid;Database=warp_guard;User Id=warp;Password=secret;TrustServerCertificate=True";

    [TimedFact]
    public void BuildServerConnectionString_KeywordNotSet_NeverBlocksAndKeepsTheTarget()
    {
        var context = new SqlConnectionStringBuilder(BaseConnectionString);

        // Act
        var server = new SqlConnectionStringBuilder(SqlServerServiceConfiguration.BuildServerConnectionString(BaseConnectionString));

        // Assert
        server.PoolBlockingPeriod.ShouldBe(PoolBlockingPeriod.NeverBlock);
        server.DataSource.ShouldBe(context.DataSource);
        server.InitialCatalog.ShouldBe(context.InitialCatalog);
        server.UserID.ShouldBe(context.UserID);
        server.Password.ShouldBe(context.Password);
        server.TrustServerCertificate.ShouldBeTrue();
    }

    [TimedTheory]
    [InlineData("Pool Blocking Period=AlwaysBlock")]
    [InlineData("PoolBlockingPeriod=Auto")]
    [InlineData("pool blocking period=AlwaysBlock")]
    public void BuildServerConnectionString_ApplicationSetsTheKeyword_KeepsItsString(string setting)
    {
        var connectionString = $"{BaseConnectionString};{setting}";

        // Act
        var server = SqlServerServiceConfiguration.BuildServerConnectionString(connectionString);

        // Assert
        server.ShouldBe(connectionString);
    }

    [TimedFact]
    public void ServerContext_UseSqlServerWithAConnectionString_OpensWithoutTheBlockingPeriod()
    {
        // The wiring half: the provider's configurator must hand the server context the derived string.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseSqlServer(BaseConnectionString));
        services.AddWarpServer<TestContext>(x => x.UseSqlServer());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Act
        var connection = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context.Database.GetConnectionString();

        // Assert
        new SqlConnectionStringBuilder(connection).PoolBlockingPeriod.ShouldBe(PoolBlockingPeriod.NeverBlock);
    }
}
