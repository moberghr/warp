using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Provider.Sqlite;
using Warp.Tests.Helpers;

namespace Warp.Tests.Providers.Sqlite;

/// <summary>
/// Where Warp's own context opens on SQLite: a database FILE with its own connections, an in-memory database on the
/// application's open connection, a named shared-cache memory database by its connection string. Either way it shares
/// the application's database (#359): an application's tests read back what Warp's services wrote, and the other way
/// round. It builds SQLite contexts, whose EF service providers would take the NoDb process past EF's twenty, so it
/// runs with the other SQLite tests.
/// </summary>
[Trait("Category", "Sqlite")]
public sealed class SqliteServerContextConfiguratorTests
{
    private static readonly string FilePath = Path.Combine(Path.GetTempPath(), "warp-tests", "never-opened.db");

    private readonly SqliteServerContextConfigurator<TestContext> _configurator = new();

    public static TheoryData<string> SqliteDatabases =>
    [
        $"Data Source={FilePath}",
        "Data Source=relative.db",
        $"Data Source=file:{FilePath}?cache=private",
        "Data Source=:memory:",
        "Data Source=shared;Mode=Memory;Cache=Shared",
        "Data Source=file:shared?mode=memory&cache=shared",
    ];

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedTheory]
    [MemberData(nameof(SqliteDatabases))]
    public void Supports_SqliteDatabase_IsTrue(string connectionString)
    {
        _configurator.Supports(Options(x => x.UseSqlite(connectionString))).ShouldBeTrue();
    }

    [TimedFact]
    public void Supports_AnotherProvider_IsFalse()
    {
        _configurator.Supports(Options(x => x.UseInMemoryDatabase("x"))).ShouldBeFalse();
    }

    // An application's test on one open in-memory connection: a connection of Warp's own would open a new, empty
    // database, so Warp's context runs on that connection.
    [TimedFact]
    public async Task WarpContext_UseSqliteOnAnOpenInMemoryConnection_ReadsWhatTheApplicationContextSaved()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        await using var provider = AddWarpOnly(x => x.UseSqlite(connection));

        await ReadsWhatTheApplicationContextSavedAsync(provider);
    }

    [TimedFact]
    public async Task WarpContext_UseSqliteOnASharedCacheMemoryDatabase_ReadsWhatTheApplicationContextSaved()
    {
        var connectionString = $"Data Source=warp-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

        // A shared-cache memory database lives while one connection to it is open: the test's own keeps it.
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync(Ct);
        await using var provider = AddWarpOnly(x => x.UseSqlite(connectionString));

        await ReadsWhatTheApplicationContextSavedAsync(provider);
    }

    // The open connection set in OnConfiguring, which the registered options never show: Warp's context finds it in the
    // options a live application context runs with, and uses that connection.
    [TimedFact]
    public async Task WarpContext_UseSqliteOnAnOpenConnectionInOnConfiguring_ReadsWhatTheApplicationContextSaved()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(connection);

        // Uncached(): Warp reads the provider from a live context built on the registered options alone, a shape of
        // this test's own.
        services.AddDbContext<OnConfiguringContext>(x => x.Uncached());
        services.AddWarp<OnConfiguringContext>(x => x.UseSqlite());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var application = scope.ServiceProvider.GetRequiredService<OnConfiguringContext>();
        await application.Database.EnsureCreatedAsync(Ct);
        var job = new Job { Id = Guid.NewGuid(), Kind = JobKind.Job, CurrentState = State.Failed, Queue = "default" };
        application.Set<Job>().Add(job);
        await application.SaveChangesAsync(Ct);

        var warpContext = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;

        warpContext.ShouldBeOfType<WarpContext<OnConfiguringContext>>();
        (await warpContext.Set<Job>().AnyAsync(x => x.Id == job.Id, Ct)).ShouldBeTrue();
    }

    // A named shared-cache memory database handed over as a connection can be opened again by its name: Warp's leases get
    // connections of their own instead of sharing the application's (one connection cannot hold two transactions).
    [TimedFact]
    public async Task WarpContext_UseSqliteOnAnOpenSharedCacheConnection_OpensItsOwnConnectionToTheSameDatabase()
    {
        await using var connection = new SqliteConnection($"Data Source=warp-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await connection.OpenAsync(Ct);
        await using var provider = AddWarpOnly(x => x.UseSqlite(connection));

        await ReadsWhatTheApplicationContextSavedAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IWarpContext>().Context.Database.GetDbConnection().ShouldNotBeSameAs(connection);
    }

    // A connection string of a database private to its connection: Warp's connection would open another, empty one.
    [TimedTheory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=private;Mode=Memory")]
    [InlineData("Data Source=")]
    public void WarpContext_UseSqliteOnAPrivateDatabaseByItsConnectionString_ThrowsNamingTheWorkingShapes(string connectionString)
    {
        using var provider = AddWarpOnly(x => x.UseSqlite(connectionString));
        using var scope = provider.CreateScope();

        var thrown = Should.Throw<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IWarpContext>());

        thrown.Message.ShouldContain("UseSqlite(connection)");
        thrown.Message.ShouldContain("Cache=Shared");
    }

    [TimedFact]
    public void WarpContext_UseSqliteOnAFile_OpensItsOwnConnection()
    {
        using var provider = AddWarpOnly(x => x.UseSqlite($"Data Source={FilePath}"));
        using var scope = provider.CreateScope();

        var warpContext = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;

        warpContext.ShouldNotBeOfType<TestContext>();
        warpContext.Database.GetDbConnection().ShouldNotBeSameAs(scope.ServiceProvider.GetRequiredService<TestContext>().Database.GetDbConnection());
    }

    private static async Task ReadsWhatTheApplicationContextSavedAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var application = scope.ServiceProvider.GetRequiredService<TestContext>();
        await application.Database.EnsureCreatedAsync(Ct);
        var job = new Job { Id = Guid.NewGuid(), Kind = JobKind.Job, CurrentState = State.Failed, Queue = "default" };
        application.Set<Job>().Add(job);
        await application.SaveChangesAsync(Ct);

        var warpContext = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;

        warpContext.ShouldNotBeOfType<TestContext>();
        (await warpContext.Set<Job>().AnyAsync(x => x.Id == job.Id, Ct)).ShouldBeTrue();
    }

    private sealed class OnConfiguringContext(DbContextOptions<OnConfiguringContext> options, SqliteConnection connection) : DbContext(options)
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (!optionsBuilder.IsConfigured)
            {
                optionsBuilder.UseSqlite(connection);
            }
        }
    }

    private static DbContextOptions<TestContext> Options(Action<DbContextOptionsBuilder> configure)
    {
        var builder = new DbContextOptionsBuilder<TestContext>();
        configure(builder);

        return builder.Options;
    }

    private static ServiceProvider AddWarpOnly(Action<DbContextOptionsBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();

        // Uncached(): a context opened on a connection makes Warp read the connection string from a context built on
        // the application's own options alone, a shape no shared host builds.
        services.AddDbContext<TestContext>(x =>
        {
            configure(x);
            x.Uncached();
        });
        services.AddWarp<TestContext>(x => x.UseSqlite());

        return services.BuildServiceProvider();
    }
}
