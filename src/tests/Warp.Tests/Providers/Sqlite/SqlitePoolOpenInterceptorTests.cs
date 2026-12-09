// net10.0 only, as the guard (SqliteInterceptors); SqliteServerContextGateTests asserts it is absent on net11.0.
#if !NET11_0_OR_GREATER
using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Shouldly;
using Warp.Provider.Sqlite;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Providers.Sqlite;

/// <summary>
/// One native open at a time per Microsoft.Data.Sqlite pool (Microsoft.Data.Sqlite 10.x hands one native handle to two
/// connections when an open races another's). The overlap is observed from inside the native open: a connection's
/// StateChange to Open is raised by SqliteConnection.Open itself, so a handler that holds there holds the open.
/// </summary>
[Trait("Category", "Sqlite")]
public sealed class SqlitePoolOpenInterceptorTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "warp-tests", $"open_{Guid.NewGuid():N}");

    private string ConnectionString => $"Data Source={Path.Combine(_directory, "warp.db")}";

    private string OtherConnectionString => $"Data Source={Path.Combine(_directory, "other.db")}";

    private string MissingFile => Path.Combine(_directory, "missing.db");

    private string MissingConnectionString => $"Data Source={MissingFile};Mode=ReadWrite";

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        Create(Path.Combine(_directory, "warp.db"));
        Create(Path.Combine(_directory, "other.db"));

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var connectionString in new[] { ConnectionString, OtherConnectionString, MissingConnectionString })
        {
            SqliteConnection.ClearPool(new SqliteConnection(connectionString));
        }

        Directory.Delete(_directory, recursive: true);

        return ValueTask.CompletedTask;
    }

    [TimedFact]
    public async Task OpenConnectionAsync_WhileAnotherOpenOnThePoolIsInProgress_WaitsUntilItEnds()
    {
        var signal = new BarrierSignal();
        var inside = 0;
        var overlapped = false;
        await using var first = Context(ConnectionString);
        ((SqliteConnection)first.Database.GetDbConnection()).StateChange += (_, e) => HoldOpen(e, signal, ref inside);
        await using var second = Context(ConnectionString);
        ((SqliteConnection)second.Database.GetDbConnection()).StateChange += (_, e) => overlapped |= e.CurrentState == ConnectionState.Open && Volatile.Read(ref inside) > 0;
        var firstOpening = Task.Run(() => first.Database.OpenConnectionAsync(Ct), Ct);
        (await signal.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue();

        var secondOpening = second.Database.OpenConnectionAsync(Ct);

        secondOpening.IsCompleted.ShouldBeFalse();
        signal.CanFinish.Release();
        await firstOpening;
        await secondOpening;
        overlapped.ShouldBeFalse();
    }

    [TimedFact]
    public async Task OpenConnectionAsync_OnAnotherDatabaseFileWhileAnOpenIsInProgress_DoesNotWait()
    {
        var signal = new BarrierSignal();
        var inside = 0;
        await using var first = Context(ConnectionString);
        ((SqliteConnection)first.Database.GetDbConnection()).StateChange += (_, e) => HoldOpen(e, signal, ref inside);
        var firstOpening = Task.Run(() => first.Database.OpenConnectionAsync(Ct), Ct);
        (await signal.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue();
        await using var other = Context(OtherConnectionString);

        var otherOpening = other.Database.OpenConnectionAsync(Ct);

        otherOpening.IsCompleted.ShouldBeTrue();
        signal.CanFinish.Release();
        await firstOpening;
        await otherOpening;
    }

    // The interceptor opens the connection inside its own ConnectionOpening, so nothing after it decides when the lock
    // is given back.
    [TimedFact]
    public async Task OpenConnectionAsync_AfterALaterInterceptorThrewInConnectionOpening_Opens()
    {
        await using (var failing = Context(ConnectionString, new ThrowingOnOpening()))
        {
            Should.Throw<InvalidOperationException>(() => failing.Database.OpenConnection());
        }

        await using var next = Context(ConnectionString);

        await next.Database.OpenConnectionAsync(Ct);

        next.Database.GetDbConnection().State.ShouldBe(ConnectionState.Open);
    }

    [TimedFact]
    public async Task OpenConnectionAsync_AfterAnOpenOfAMissingFileFailed_Opens()
    {
        await using (var failing = Context(MissingConnectionString))
        {
            await Should.ThrowAsync<SqliteException>(() => failing.Database.OpenConnectionAsync(Ct));
        }

        Create(MissingFile);
        await using var next = Context(MissingConnectionString);

        await next.Database.OpenConnectionAsync(Ct);

        next.Database.GetDbConnection().State.ShouldBe(ConnectionState.Open);
    }

    [TimedFact]
    public async Task OpenConnectionAsync_CancelledWhileWaitingForThePool_ThrowsAndLeavesTheLockFree()
    {
        var signal = new BarrierSignal();
        var inside = 0;
        await using var first = Context(ConnectionString);
        ((SqliteConnection)first.Database.GetDbConnection()).StateChange += (_, e) => HoldOpen(e, signal, ref inside);
        var firstOpening = Task.Run(() => first.Database.OpenConnectionAsync(Ct), Ct);
        (await signal.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue();
        await using var second = Context(ConnectionString);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var waiting = second.Database.OpenConnectionAsync(cancellation.Token);

        waiting.IsCompleted.ShouldBeFalse();
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => waiting);
        signal.CanFinish.Release();
        await firstOpening;
        SqlitePoolOpenInterceptor.LockOf(ConnectionString)!.CurrentCount.ShouldBe(1);
    }

    [TimedTheory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=warp;Mode=Memory;Cache=Shared")]
    [InlineData("Data Source=warp.db;Pooling=False")]
    [InlineData("")]
    public void LockOf_ConnectionMicrosoftDataSqliteDoesNotPool_IsNull(string connectionString) =>
        SqlitePoolOpenInterceptor.LockOf(connectionString).ShouldBeNull();

    [TimedFact]
    public void LockOf_SameConnectionStringTwice_IsOneLock() =>
        SqlitePoolOpenInterceptor.LockOf(ConnectionString).ShouldBeSameAs(SqlitePoolOpenInterceptor.LockOf(ConnectionString));

    [TimedFact]
    public void LockOf_ConnectionOfAnotherProvider_IsNull()
    {
        using var connection = new NpgsqlConnection("Host=localhost");

        SqlitePoolOpenInterceptor.LockOf(connection).ShouldBeNull();
    }

    // Holds the native open of a connection (its StateChange to Open is raised inside SqliteConnection.Open) until the
    // test lets it finish.
    private static void HoldOpen(StateChangeEventArgs e, BarrierSignal signal, ref int inside)
    {
        if (e.CurrentState != ConnectionState.Open)
        {
            return;
        }

        Interlocked.Increment(ref inside);
        signal.Running.Release();
        signal.CanFinish.Wait(Ct);
        Interlocked.Decrement(ref inside);
    }

    private static void Create(string file)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ConnectionString);
        connection.Open();
    }

    private static DbContext Context(string connectionString, IInterceptor? after = null)
    {
        var builder = new DbContextOptionsBuilder()
            .UseSqlite(connectionString)
            .AddInterceptors(SqlitePoolOpenInterceptor.Instance);
        if (after is not null)
        {
            builder.AddInterceptors(after);
        }

        return new DbContext(builder.Options);
    }

    private sealed class ThrowingOnOpening : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
            throw new InvalidOperationException("An interceptor after the pool's open lock failed.");
    }
}
#endif
