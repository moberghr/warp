using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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

    [TimedTheory]
    [InlineData("Name=ConnectionStrings:Warp", "ConnectionStrings:Warp")]
    [InlineData("Name=Warp", "ConnectionStrings:Warp")]
    [InlineData("name=Warp", "Warp")]
    public void BuildServerConnectionString_NamedStringTheConfigurationHolds_NeverBlocksTheStringItNames(string named, string key)
    {
        // As EF resolves a named string: the key itself, then under ConnectionStrings.
        var configuration = Configuration(key, BaseConnectionString);

        // Act
        var server = new SqlConnectionStringBuilder(SqlServerServiceConfiguration.BuildServerConnectionString(named, configuration));

        // Assert
        server.PoolBlockingPeriod.ShouldBe(PoolBlockingPeriod.NeverBlock);
        server.DataSource.ShouldBe(new SqlConnectionStringBuilder(BaseConnectionString).DataSource);
    }

    [TimedFact]
    public void BuildServerConnectionString_NamedStringItCannotResolve_KeepsItsString()
    {
        const string named = "Name=ConnectionStrings:Warp";

        // Act: no configuration, and a configuration without the entry. EF reports the missing entry when it opens.
        var withoutConfiguration = SqlServerServiceConfiguration.BuildServerConnectionString(named);
        var withoutEntry = SqlServerServiceConfiguration.BuildServerConnectionString(named, Configuration("ConnectionStrings:Other", BaseConnectionString));

        // Assert
        withoutConfiguration.ShouldBe(named);
        withoutEntry.ShouldBe(named);
    }

    [TimedTheory]
    [InlineData("not a connection string")]
    [InlineData("Server=unreachable.invalid;Not A SqlClient Keyword=1")]
    public void BuildServerConnectionString_StringItCannotRead_KeepsIt(string connectionString)
    {
        // Act
        var server = SqlServerServiceConfiguration.BuildServerConnectionString(connectionString);

        // Assert: EF opens it, or refuses it, as it did before.
        server.ShouldBe(connectionString);
    }

    [TimedFact]
    public void ServerContext_UseSqlServerWithANamedString_OpensTheNamedDatabaseWithoutTheBlockingPeriod()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Configuration("ConnectionStrings:Warp", BaseConnectionString));
        services.AddDbContext<TestContext>(x => x.UseSqlServer("Name=ConnectionStrings:Warp"));
        services.AddWarpServer<TestContext>(x => x.UseSqlServer());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Act
        var connection = new SqlConnectionStringBuilder(scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context.Database.GetConnectionString());

        // Assert
        connection.PoolBlockingPeriod.ShouldBe(PoolBlockingPeriod.NeverBlock);
        connection.InitialCatalog.ShouldBe("warp_guard");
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

    private static IConfiguration Configuration(string key, string value) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(key, value)])
            .Build();
}
