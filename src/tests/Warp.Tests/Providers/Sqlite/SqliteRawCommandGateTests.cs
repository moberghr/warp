using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Queries;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

/// <summary>
/// The provider's raw commands (EF's interceptors never see them) take Warp's write gate themselves: an auto-commit
/// write through <c>OnConnectionAsync</c> (the cluster-task statements) and a transaction of the provider's own through
/// <c>InTransactionAsync</c> (the heartbeat). Each waits for another writer and gives the gate back, also when its
/// statement throws. The connection is kept open, so the close backstop cannot be what released it.
/// </summary>
[Trait("Category", "Sqlite")]
public sealed class SqliteRawCommandGateTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "warp-tests", $"raw_{Guid.NewGuid():N}");

    private string File => Path.Combine(_directory, "warp.db");

    private string ConnectionString => $"Data Source={File};Default Timeout=5";

    private SqliteWriteGate Gate => SqliteWriteGate.ForFile(File);

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        await using var context = Gated();
        await context.Database.EnsureCreatedAsync(Ct);
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearPool(new SqliteConnection(ConnectionString));
        Directory.Delete(_directory, recursive: true);

        return ValueTask.CompletedTask;
    }

    [TimedFact]
    public async Task RegisterClusterTasksAsync_AnotherWriterHoldsTheGate_WaitsAndThenReleasesIt()
    {
        await using var holder = Gated();
        await using var transaction = await holder.Database.BeginTransactionAsync(Ct);
        await using var context = Gated();
        await context.Database.OpenConnectionAsync(Ct);

        var registering = Queries(context).RegisterClusterTasksAsync(context, [new ClusterTaskRegistration("task", 5)], Ct);

        registering.IsCompleted.ShouldBeFalse();
        await transaction.CommitAsync(Ct);
        await registering;
        Gate.Holder.ShouldBeNull();
    }

    // The gate is held by a placeholder that holds no SQLite lock, so the call can only be pending because it waits on
    // the gate: it took the gate before its statement threw.
    [TimedFact]
    public async Task RenewClusterTaskLeaseAsync_TheStatementThrows_TookTheGateAndReleasesIt()
    {
        await using var context = Gated();
        await context.Database.ExecuteSqlRawAsync("DROP TABLE \"ClusterTask\"", Ct);
        await context.Database.OpenConnectionAsync(Ct);

        var placeholder = new object();
        (await Gate.AcquireAsync(placeholder, TimeSpan.Zero, Ct)).ShouldBeTrue();

        var renewing = Queries(context).RenewClusterTaskLeaseAsync(context, "task", Guid.NewGuid(), Ct);

        renewing.IsCompleted.ShouldBeFalse("the statement waits for the gate");
        Gate.Release(placeholder);
        await Should.ThrowAsync<SqliteException>(() => renewing);
        Gate.Holder.ShouldBeNull();
    }

    [TimedFact]
    public async Task HeartbeatAsync_AnotherWriterHoldsTheGate_WaitsAndThenReleasesIt()
    {
        await using var holder = Gated();
        await using var transaction = await holder.Database.BeginTransactionAsync(Ct);
        await using var context = Gated();
        await context.Database.OpenConnectionAsync(Ct);

        var beating = Queries(context).HeartbeatAsync(context, Guid.NewGuid(), DateTime.UtcNow, null, null, writeLocalTime: false, Ct);

        beating.IsCompleted.ShouldBeFalse();
        await transaction.CommitAsync(Ct);
        (await beating).ShouldBeNull();
        Gate.Holder.ShouldBeNull();
    }

    [TimedFact]
    public async Task HeartbeatAsync_AStatementInItsOwnTransactionThrows_TookTheGateAndReleasesIt()
    {
        await using var context = Gated();
        await context.Database.ExecuteSqlRawAsync("DROP TABLE \"WorkerGroup\"", Ct);
        await context.Database.OpenConnectionAsync(Ct);

        var placeholder = new object();
        (await Gate.AcquireAsync(placeholder, TimeSpan.Zero, Ct)).ShouldBeTrue();

        var beating = Queries(context).HeartbeatAsync(context, Guid.NewGuid(), DateTime.UtcNow, null, null, writeLocalTime: false, Ct);

        beating.IsCompleted.ShouldBeFalse("the transaction waits for the gate");
        Gate.Release(placeholder);
        await Should.ThrowAsync<SqliteException>(() => beating);
        Gate.Holder.ShouldBeNull();
    }

    [TimedFact]
    public async Task RunUnderTransactionLockAsync_WorkCompleted_ReleasesTheKey()
    {
        await using var context = Gated();

        await Queries(context).RunUnderTransactionLockAsync(context, "warp:slo-seed", (_, _) => Task.FromResult(1), Ct);

        Gate.TryHoldKey("warp:slo-seed").ShouldBeTrue();
        Gate.ReleaseKey("warp:slo-seed");
    }

    [TimedFact]
    public async Task RunUnderTransactionLockAsync_WorkThrew_ReleasesTheKeyAndTheGate()
    {
        await using var context = Gated();

        await Should.ThrowAsync<InvalidOperationException>(() =>
            Queries(context).RunUnderTransactionLockAsync<int>(context, "warp:slo-seed", (_, _) => throw new InvalidOperationException("boom"), Ct));

        Gate.TryHoldKey("warp:slo-seed").ShouldBeTrue();
        Gate.ReleaseKey("warp:slo-seed");
        Gate.Holder.ShouldBeNull();
    }

    private static SqliteWarpSqlQueries<TestContext> Queries(TestContext context) => new(WarpJobTableNames.FromModel(context.Model));

    private TestContext Gated() =>
        new(
            new DbContextOptionsBuilder<TestContext>()
                .UseSqlite(ConnectionString)
                .AddInterceptors(SqliteWriteGateInterceptor.Instance)
                .Options,
            schema: null);
}
