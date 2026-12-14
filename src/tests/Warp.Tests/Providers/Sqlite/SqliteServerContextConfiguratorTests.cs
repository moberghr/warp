using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

/// <summary>
/// Which application contexts Warp's own contexts can follow on SQLite: only one on a database FILE, which the Warp
/// contexts open with their own connections. Anything in memory keeps Warp's services on the application's context
/// (#359): an application's tests on a private in-memory database still read back what they published. Nothing here
/// opens a connection, but it builds SQLite contexts, whose EF service providers would take the NoDb process past EF's
/// twenty, so it runs with the other SQLite tests.
/// </summary>
[Trait("Category", "Sqlite")]
public sealed class SqliteServerContextConfiguratorTests
{
    private static readonly string FilePath = Path.Combine(Path.GetTempPath(), "warp-tests", "never-opened.db");

    private readonly SqliteServerContextConfigurator<TestContext> _configurator = new();

    public static TheoryData<string> FileDatabases =>
    [
        $"Data Source={FilePath}",
        "Data Source=relative.db",
        $"Data Source=file:{FilePath}?cache=private",
        $"Data Source={FilePath};Mode=ReadWriteCreate",
    ];

    public static TheoryData<string> DatabasesWithoutAFile =>
    [
        "Data Source=:memory:",
        "Data Source=shared;Mode=Memory;Cache=Shared",
        "Data Source=file::memory:?cache=shared",
        "Data Source=file:shared?mode=memory&cache=shared",
        "Data Source=",
    ];

    [TimedTheory]
    [MemberData(nameof(FileDatabases))]
    public void Supports_FileDatabase_IsTrue(string connectionString)
    {
        _configurator.Supports(Options(x => x.UseSqlite(connectionString))).ShouldBeTrue();
    }

    [TimedTheory]
    [MemberData(nameof(DatabasesWithoutAFile))]
    public void Supports_DatabaseWithoutAFile_IsFalse(string connectionString)
    {
        _configurator.Supports(Options(x => x.UseSqlite(connectionString))).ShouldBeFalse();
    }

    [TimedFact]
    public void Supports_AnOpenInMemoryConnection_IsFalse()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");

        _configurator.Supports(Options(x => x.UseSqlite(connection))).ShouldBeFalse();
    }

    [TimedFact]
    public void Supports_AConnectionOnAFile_IsTrue()
    {
        using var connection = new SqliteConnection($"Data Source={FilePath}");

        _configurator.Supports(Options(x => x.UseSqlite(connection))).ShouldBeTrue();
    }

    [TimedFact]
    public void Supports_AnotherProvider_IsFalse()
    {
        _configurator.Supports(Options(x => x.UseInMemoryDatabase("x"))).ShouldBeFalse();
    }

    [TimedFact]
    public void WarpContext_UseSqliteOnAnInMemoryDatabase_IsTheApplicationContext()
    {
        using var provider = AddWarpOnly("Data Source=:memory:");
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IWarpContext>().Context.ShouldBeOfType<TestContext>();
    }

    [TimedFact]
    public void WarpContext_UseSqliteOnAFile_IsWarpsOwnContext()
    {
        using var provider = AddWarpOnly($"Data Source={FilePath}");
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IWarpContext>().Context.ShouldNotBeOfType<TestContext>();
    }

    private static DbContextOptions<TestContext> Options(Action<DbContextOptionsBuilder> configure)
    {
        var builder = new DbContextOptionsBuilder<TestContext>();
        configure(builder);

        return builder.Options;
    }

    private static ServiceProvider AddWarpOnly(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseSqlite(connectionString));
        services.AddWarp<TestContext>(x => x.UseSqlite());

        return services.BuildServiceProvider();
    }
}
