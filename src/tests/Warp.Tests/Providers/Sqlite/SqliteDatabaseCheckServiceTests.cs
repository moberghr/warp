using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Warp.Core;
using Warp.Provider.Sqlite;
using Warp.Worker;

namespace Warp.Tests.Providers.Sqlite;

/// <summary>
/// The SQLite startup check as a host runs it: each setup the provider does not support refuses to start with its
/// own message, and an application that only publishes on an in-memory database (its tests) is left alone. Each test
/// gets a database file of its own in a temporary directory.
/// </summary>
[Trait("Category", "Sqlite")]
public sealed class SqliteDatabaseCheckServiceTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "warp-tests", $"check_{Guid.NewGuid():N}");

    private string File => Path.Combine(_directory, "app.db");

    private string FileConnectionString => $"Data Source={File}";

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearPool(new SqliteConnection(FileConnectionString));
        Directory.Delete(_directory, recursive: true);

        return ValueTask.CompletedTask;
    }

    [TimedFact]
    public async Task StartAsync_ServerOnAnInMemoryDatabase_ThrowsAskingForAFile()
    {
        await using var provider = Build("Data Source=:memory:", server: true, schema: null);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(provider).StartAsync(Ct));

        exception.Message.ShouldContain("FILE database");
    }

    [TimedFact]
    public async Task StartAsync_PublisherOnAnInMemoryDatabase_StandsDown()
    {
        await using var provider = Build("Data Source=:memory:", server: false, schema: "warp");

        await Should.NotThrowAsync(() => Check(provider).StartAsync(Ct));
    }

    [TimedFact]
    public async Task StartAsync_ASchemaConfigured_ThrowsNamingTheSetting()
    {
        await CreateDatabaseAsync(walMode: true);
        await using var provider = Build(FileConnectionString, server: true, schema: "warp");

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(provider).StartAsync(Ct));

        exception.Message.ShouldContain("opt.Schema = null");
    }

    [TimedFact]
    public async Task StartAsync_DatabaseNotInWalMode_ThrowsNamingThePragma()
    {
        await CreateDatabaseAsync(walMode: false);
        await using var provider = Build(FileConnectionString, server: true, schema: null);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(provider).StartAsync(Ct));

        exception.Message.ShouldContain("PRAGMA journal_mode=WAL;");
    }

    [TimedFact]
    public async Task StartAsync_DatabaseFileMissing_ThrowsWithoutCreatingIt()
    {
        await using var provider = Build(FileConnectionString, server: true, schema: null);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(provider).StartAsync(Ct));

        exception.Message.ShouldContain("must exist");
        System.IO.File.Exists(File).ShouldBeFalse();
    }

    [TimedFact]
    public async Task StartAsync_WalFileDatabaseWithoutASchema_Starts()
    {
        await CreateDatabaseAsync(walMode: true);
        await using var provider = Build(FileConnectionString, server: true, schema: null);

        await Should.NotThrowAsync(() => Check(provider).StartAsync(Ct));
    }

    private static SqliteDatabaseCheckService<TestContext> Check(ServiceProvider provider) =>
        provider.GetServices<IHostedService>().OfType<SqliteDatabaseCheckService<TestContext>>().Single();

    private static ServiceProvider Build(string connectionString, bool server, string? schema)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseSqlite(connectionString));
        if (server)
        {
            services.AddWarpServer<TestContext>(x =>
            {
                x.Schema = schema;
                x.UseSqlite();
            });
        }
        else
        {
            services.AddWarp<TestContext>(x =>
            {
                x.Schema = schema;
                x.UseSqlite();
            });
        }

        return services.BuildServiceProvider();
    }

    // EnsureCreated puts a new database in WAL mode; the other mode is set by hand, as a database created some other
    // way would have it.
    private async Task CreateDatabaseAsync(bool walMode)
    {
        await using var context = new TestContext(new DbContextOptionsBuilder<TestContext>().UseSqlite(FileConnectionString).Options, schema: null);
        await context.Database.EnsureCreatedAsync(Ct);
        if (!walMode)
        {
            await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=DELETE;", Ct);
        }
    }
}
