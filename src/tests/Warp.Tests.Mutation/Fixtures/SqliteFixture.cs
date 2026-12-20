using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Mutation.Fixtures;

/// <summary>
/// One in-memory SQLite database for the whole collection, fast enough to run under Stryker. It is a named shared-cache
/// database (<c>Mode=Memory;Cache=Shared</c>), kept alive by the open <see cref="_connection"/>, so a connection opened
/// from its connection string reaches the same database: tests that build an <c>AddWarp</c> host on the fixture
/// (<c>AddWarpOnlyTestHost</c>) configure the application's context with that string, and the SQLite provider refuses a
/// database private to one connection (<c>DataSource=:memory:</c>), whose new connections would each open an empty one.
/// </summary>
public class SqliteFixture : IAsyncLifetime, IDatabaseFixture
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = $"warp_mutation_{Guid.NewGuid():N}",
        Mode = SqliteOpenMode.Memory,
        Cache = SqliteCacheMode.Shared,
    }.ConnectionString;

    private SqliteConnection _connection = null!;

    public WarpTestServer? TestServer => null;

    public async ValueTask InitializeAsync()
    {
        _connection = new SqliteConnection(_connectionString);
        await _connection.OpenAsync(Xunit.TestContext.Current.CancellationToken);

        await using var context = CreateContext();
        await context.Database.EnsureCreatedAsync(Xunit.TestContext.Current.CancellationToken);
    }

    public async Task ResetAsync()
    {
        await using var context = CreateContext();
        await context.Database.EnsureDeletedAsync(Xunit.TestContext.Current.CancellationToken);
        await context.Database.EnsureCreatedAsync(Xunit.TestContext.Current.CancellationToken);
    }

    public TestContext CreateContext()
    {
        return new TestContext(
            new DbContextOptionsBuilder<TestContext>()
                .UseSqlite(_connection)
                .Options,
            schema: null);
    }

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync();
    }
}

[CollectionDefinition]
public class SqliteCollection : ICollectionFixture<SqliteFixture>;
