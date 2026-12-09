using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

// The application's own context behind the write gate, through a real AddWarp + UseSqlite() host
// (IWarpApplicationContextInterceptors): its writes and Warp's queue on one gate, without a thread, in both directions.
// A context that is not on a SQLite file has no gate and saves as before.
[Trait("Category", "Sqlite")]
public sealed class SqliteApplicationContextGateTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "warp-tests", $"appgate_{Guid.NewGuid():N}");

    private string File => Path.Combine(_directory, "app.db");

    private string ConnectionString => $"Data Source={File};Default Timeout=5";

    private SqliteWriteGate Gate => SqliteWriteGate.ForFile(File);

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        await using var context = new TestContext(new DbContextOptionsBuilder<TestContext>().UseSqlite(ConnectionString).Options);
        await context.Database.EnsureCreatedAsync(Ct);
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearPool(new SqliteConnection(ConnectionString));
        Directory.Delete(_directory, recursive: true);

        return ValueTask.CompletedTask;
    }

    [TimedFact]
    public async Task SaveChangesAsync_ApplicationContextWhileAWarpContextHoldsATransaction_WaitsOnTheGateUntilItCommits()
    {
        await using var provider = AddWarp(x => x.UseSqlite(ConnectionString));
        await using var warpScope = provider.CreateAsyncScope();
        var warp = warpScope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
        await using var transaction = await warp.Database.BeginTransactionAsync(Ct);
        await using var applicationScope = provider.CreateAsyncScope();
        var application = applicationScope.ServiceProvider.GetRequiredService<TestContext>();
        application.TestLogs.Add(new TestLog());

        var saving = application.SaveChangesAsync(Ct);

        saving.IsCompleted.ShouldBeFalse("the application's save waits on the gate, not in the driver's busy wait on this thread");
        await transaction.CommitAsync(Ct);
        await saving;
        Gate.Holder.ShouldBeNull();
    }

    [TimedFact]
    public async Task SaveChangesAsync_WarpContextWhileTheApplicationContextHoldsATransaction_WaitsOnTheGateUntilItCommits()
    {
        await using var provider = AddWarp(x => x.UseSqlite(ConnectionString));
        await using var applicationScope = provider.CreateAsyncScope();
        var application = applicationScope.ServiceProvider.GetRequiredService<TestContext>();
        await using var transaction = await application.Database.BeginTransactionAsync(Ct);
        await using var warpScope = provider.CreateAsyncScope();
        var warp = warpScope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
        warp.Set<RateLimitBucket>().Add(new RateLimitBucket { Name = "waits", WindowStartUtc = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });

        var saving = warp.SaveChangesAsync(Ct);

        saving.IsCompleted.ShouldBeFalse("Warp's save waits on the gate the application's transaction holds");
        await transaction.CommitAsync(Ct);
        await saving;
        Gate.Holder.ShouldBeNull();
    }

    // The application's tests on EF Core in-memory: Warp's services fall back to that context (#359) and the
    // interceptor, which only acts on a SQLite connection, leaves it alone.
    [TimedFact]
    public async Task SaveChangesAsync_ApplicationContextOnAnotherProvider_SavesWithoutAGate()
    {
        await using var provider = AddWarp(x => x.UseInMemoryDatabase($"appgate-{Guid.NewGuid():N}"));
        await using var scope = provider.CreateAsyncScope();
        var application = scope.ServiceProvider.GetRequiredService<TestContext>();
        application.TestLogs.Add(new TestLog());

        var saved = await application.SaveChangesAsync(Ct);

        saved.ShouldBe(1);
    }

    // An in-memory SQLite database has no file, so no gate: private to its connection, it has no other writer.
    [TimedFact]
    public async Task SaveChangesAsync_ApplicationContextOnAnInMemorySqliteDatabase_SavesWithoutAGate()
    {
        await using var provider = AddWarp(x => x.UseSqlite("Data Source=:memory:"));
        await using var scope = provider.CreateAsyncScope();
        var application = scope.ServiceProvider.GetRequiredService<TestContext>();
        await application.Database.OpenConnectionAsync(Ct);
        await application.Database.EnsureCreatedAsync(Ct);
        application.TestLogs.Add(new TestLog());

        var saved = await application.SaveChangesAsync(Ct);

        saved.ShouldBe(1);
    }

    private static ServiceProvider AddWarp(Action<DbContextOptionsBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(configure);
        services.AddWarp<TestContext>(x => x.UseSqlite());

        return services.BuildServiceProvider();
    }
}
