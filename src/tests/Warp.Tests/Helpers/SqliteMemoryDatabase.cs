using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Warp.Tests.Helpers;

// An application's test database on SQLite in memory, as testing-apps.md recommends: one open connection the test owns,
// used by the application's context and, through opt.UseSqlite(), by Warp's own (rule 2.14). The application's context
// is a test-only shape, built uncached (EfServiceProviderCaching); Warp's context on SQLite is one cached shape.
internal sealed class SqliteMemoryDatabase : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public SqliteMemoryDatabase()
    {
        _connection.Open();
    }

    public void Configure(DbContextOptionsBuilder builder) => builder.UseSqlite(_connection).Uncached();

    // The application's tables, Warp's included, as its migrations would create them.
    public static async Task CreateAsync<TContext>(IServiceProvider services)
        where TContext : DbContext
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TContext>().Database.EnsureCreatedAsync(Xunit.TestContext.Current.CancellationToken);
    }

    public void Dispose() => _connection.Dispose();
}

internal static class SqliteMemoryDatabaseServiceCollectionExtensions
{
    // TContext on a SQLite memory database the container owns (disposed with it), for a test that registers its host in
    // one place. Pair it with opt.UseSqlite().
    public static IServiceCollection AddSqliteMemoryDbContext<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        services.AddSingleton(_ => new SqliteMemoryDatabase());
        services.AddDbContext<TContext>((sp, x) => sp.GetRequiredService<SqliteMemoryDatabase>().Configure(x));

        return services;
    }
}
