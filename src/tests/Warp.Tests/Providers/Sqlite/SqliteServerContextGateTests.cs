using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Provider.Sqlite;
using Warp.Worker;

namespace Warp.Tests.Providers.Sqlite;

/// <summary>
/// The write gate as a real host wires it: <c>AddWarpServer</c> + <c>UseSqlite()</c> on a file, Warp's own contexts
/// resolved from the container. These fail if the configurator stops adding the interceptor, if the server's and the
/// dashboard's leases of Warp's one context stop sharing one options shape (rule 2.14) or one gate, or if a pooled lease
/// returned with its transaction open keeps the gate.
/// </summary>
[Trait("Category", "Sqlite")]
public sealed class SqliteServerContextGateTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "warp-tests", $"host_{Guid.NewGuid():N}");

    private string File => Path.Combine(_directory, "warp.db");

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
    public async Task SaveChangesAsync_WarpContextWhileTheServerContextHoldsATransaction_WaitsOnTheGateUntilItCommits()
    {
        await using var provider = Build();
        await using var serverScope = provider.CreateAsyncScope();
        var server = serverScope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        await using var transaction = await server.Database.BeginTransactionAsync(Ct);
        Gate.IsHeldBy(server.Database.GetDbConnection()).ShouldBeTrue("the configurator wires the gate into the server context");
        await using var warpScope = provider.CreateAsyncScope();
        var warp = warpScope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
        warp.Set<RateLimitBucket>().Add(new RateLimitBucket { Name = "waits", WindowStartUtc = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });

        var saving = warp.SaveChangesAsync(Ct);

        saving.IsCompleted.ShouldBeFalse();
        await transaction.CommitAsync(Ct);
        (await saving).ShouldBe(1);
    }

    // One scope holds one lease per abstraction (rule 2.14): two instances, two connections, one gate per file.
    [TimedFact]
    public async Task SaveChangesAsync_WarpLeaseWhileTheServerLeaseOfTheSameScopeHoldsATransaction_WaitsOnTheGateUntilItCommits()
    {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();
        var server = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        var warp = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
        warp.ShouldNotBeSameAs(server);
        await using var transaction = await server.Database.BeginTransactionAsync(Ct);
        warp.Set<RateLimitBucket>().Add(new RateLimitBucket { Name = "same-scope", WindowStartUtc = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });

        var saving = warp.SaveChangesAsync(Ct);

        saving.IsCompleted.ShouldBeFalse();
        await transaction.CommitAsync(Ct);
        (await saving).ShouldBe(1);
    }

    // The pool guard exists for Microsoft.Data.Sqlite 10.x only: on both of Warp's seams on net10.0, on neither on net11.0.
    [TimedFact]
    public void Interceptors_WarpsContextAndTheApplicationsContext_HaveThePoolGuardOnlyOnNet10()
    {
        using var provider = Build();
        using var scope = provider.CreateScope();
        var server = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        var application = scope.ServiceProvider.GetRequiredService<TestContext>();

        var names = new[] { server, application }
            .SelectMany(x => x.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!.Interceptors!)
            .Select(x => x.GetType().Name)
            .ToList();

        names.Count(x => string.Equals(x, "SqliteWriteGateInterceptor", StringComparison.Ordinal)).ShouldBe(2);
#if NET11_0_OR_GREATER
        names.ShouldNotContain("SqlitePoolOpenInterceptor");
#else
        names.Count(x => string.Equals(x, "SqlitePoolOpenInterceptor", StringComparison.Ordinal)).ShouldBe(2);
#endif
    }

    [TimedFact]
    public void ServerContext_TwoHostsOnSqlite_ShareEfsInternalServiceProvider()
    {
        using var first = Build();
        using var second = Build();
        using var firstScope = first.CreateScope();
        using var secondScope = second.CreateScope();

        var firstContext = firstScope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

        firstContext.GetService<IModelSource>().ShouldBeSameAs(secondScope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context.GetService<IModelSource>());
    }

    [TimedFact]
    public void ServerContextAndWarpContext_OnSqlite_ShareEfsInternalServiceProvider()
    {
        using var provider = Build();
        using var scope = provider.CreateScope();

        var server = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

        server.GetService<IModelSource>().ShouldBeSameAs(scope.ServiceProvider.GetRequiredService<IWarpContext>().Context.GetService<IModelSource>());
    }

    [TimedFact]
    public async Task DisposeAsync_ScopeOfAPooledServerContextWithAnOpenTransaction_ReleasesTheGate()
    {
        await using var provider = Build();
        var scope = provider.CreateAsyncScope();
        var server = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        await server.Database.BeginTransactionAsync(Ct);
        Gate.IsHeldBy(server.Database.GetDbConnection()).ShouldBeTrue();

        await scope.DisposeAsync();

        Gate.Holder.ShouldBeNull();
    }

    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseSqlite(ConnectionString));
        services.AddWarpServer<TestContext>(x => x.UseSqlite());

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
