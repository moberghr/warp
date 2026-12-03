using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using SQLitePCL;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Provider.Sqlite;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Providers.Sqlite;

/// <summary>
/// The write gate as Warp's own contexts meet it, through EF on a real database file: a writer waits behind another
/// writer's transaction without a thread, a read never waits, and the gate is given back on every way a write can end.
/// Each test has a file (and so a gate) of its own.
/// </summary>
[Trait("Category", "Sqlite")]
public sealed class SqliteWriteGateInterceptorTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "warp-tests", $"gate_{Guid.NewGuid():N}");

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
        SqliteConnection.ClearPool(new SqliteConnection($"Data Source={File};Default Timeout=1"));
        Directory.Delete(_directory, recursive: true);

        return ValueTask.CompletedTask;
    }

    [TimedFact]
    public async Task SaveChangesAsync_WhileAnotherContextsTransactionHoldsTheGate_WaitsWithoutAThreadAndThenWrites()
    {
        await using var holder = Gated();
        await using var transaction = await holder.Database.BeginTransactionAsync(Ct);
        await using var writer = Gated();
        writer.Set<RateLimitBucket>().Add(Bucket("waits"));

        var saving = writer.SaveChangesAsync(Ct);

        saving.IsCompleted.ShouldBeFalse();
        await transaction.CommitAsync(Ct);
        (await saving).ShouldBe(1);
    }

    [TimedFact]
    public async Task ToListAsync_WhileAnotherContextsTransactionHoldsTheGate_ReadsAtOnce()
    {
        await using var holder = Gated();
        await using var transaction = await holder.Database.BeginTransactionAsync(Ct);
        await using var reader = Gated();

        var reading = reader.Set<Job>().AsNoTracking().ToListAsync(Ct);

        (await reading.WaitAsync(TimeSpan.FromSeconds(2), Ct)).ShouldBeEmpty();
    }

    // The release tests keep the connection open (OpenConnectionAsync), so the close backstop cannot be what released
    // the gate: each fails if its own release path is removed.
    [TimedFact]
    public async Task CommitAsync_TransactionHeldTheGate_ReleasesIt()
    {
        await using var context = Gated();
        await context.Database.OpenConnectionAsync(Ct);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        Gate.IsHeldBy(context.Database.GetDbConnection()).ShouldBeTrue();

        await transaction.CommitAsync(Ct);

        Gate.Holder.ShouldBeNull();
        context.Database.GetDbConnection().State.ShouldBe(System.Data.ConnectionState.Open);
    }

    [TimedFact]
    public async Task RollbackAsync_TransactionHeldTheGate_ReleasesIt()
    {
        await using var context = Gated();
        await context.Database.OpenConnectionAsync(Ct);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        Gate.IsHeldBy(context.Database.GetDbConnection()).ShouldBeTrue();

        await transaction.RollbackAsync(Ct);

        Gate.Holder.ShouldBeNull();
        context.Database.GetDbConnection().State.ShouldBe(System.Data.ConnectionState.Open);
    }

    // No EF event marks a transaction disposed without commit or rollback: the connection's close is what releases it.
    [TimedFact]
    public async Task DisposeAsync_ContextWithAnOpenTransaction_ReleasesTheGate()
    {
        var context = Gated();
        await context.Database.BeginTransactionAsync(Ct);
        Gate.IsHeldBy(context.Database.GetDbConnection()).ShouldBeTrue();

        await context.DisposeAsync();

        Gate.Holder.ShouldBeNull();
    }

    [TimedFact]
    public async Task SaveChangesAsync_ACommandThatFails_ReleasesTheGate()
    {
        await using (var seed = Gated())
        {
            seed.Set<RateLimitBucket>().Add(Bucket("duplicate"));
            await seed.SaveChangesAsync(Ct);
        }

        var observer = new GateObserver(Gate);
        await using var context = Gated(observer: observer);
        await context.Database.OpenConnectionAsync(Ct);
        context.Set<RateLimitBucket>().Add(Bucket("duplicate"));

        await Should.ThrowAsync<DbUpdateException>(() => context.SaveChangesAsync(Ct));

        observer.HeldWhileExecuting.ShouldBe(true);
        Gate.Holder.ShouldBeNull();
        context.Database.GetDbConnection().State.ShouldBe(System.Data.ConnectionState.Open);
    }

    [TimedFact]
    public async Task DisposeAsync_AWriteThatReturnsRows_HoldsTheGateWhileTheReaderIsOpenAndReleasesItAfter()
    {
        await SeedJobsAsync(2);
        await using var context = Gated();
        await context.Database.OpenConnectionAsync(Ct);
        var rows = context.Set<Job>()
            .FromSqlRaw($"UPDATE \"Job\" SET \"CurrentState\" = {(int)State.Processing} RETURNING *")
            .AsAsyncEnumerable()
            .GetAsyncEnumerator(Ct);
        (await rows.MoveNextAsync()).ShouldBeTrue();
        Gate.IsHeldBy(context.Database.GetDbConnection()).ShouldBeTrue("the statement is still open");

        await rows.DisposeAsync();

        Gate.Holder.ShouldBeNull();
        context.Database.GetDbConnection().State.ShouldBe(System.Data.ConnectionState.Open);
    }

    // EF raises the reader's closing event before it closes the reader, and a write read only part way still holds
    // SQLite's lock until then: the gate must not let the next writer on before SQLite does.
    [TimedFact]
    public async Task DisposeAsync_AWriteReadPartWay_ReleasesTheGateOnlyOnceSqliteReleasedItsLock()
    {
        await SeedJobsAsync(3);
        var observer = new GateObserver(Gate, ConnectionString);
        await using var context = Gated(observer: observer);
        var rows = context.Set<Job>()
            .FromSqlRaw($"UPDATE \"Job\" SET \"CurrentState\" = {(int)State.Processing} RETURNING *")
            .AsAsyncEnumerable()
            .GetAsyncEnumerator(Ct);
        (await rows.MoveNextAsync()).ShouldBeTrue();

        await rows.DisposeAsync();

        observer.ReleasedWhileSqliteLocked.ShouldBe(false);
    }

    [TimedFact]
    public async Task BeginTransactionAsync_TheDatabaseLockedPastTheTimeout_FailsBusyAndReleasesTheGate()
    {
        // Another process (a raw connection, outside the gate) holds SQLite's write lock.
        await using var otherProcess = new SqliteConnection(ConnectionString);
        await otherProcess.OpenAsync(Ct);
        await using var held = await otherProcess.BeginTransactionAsync(Ct);
        await using var context = Gated($"Data Source={File};Default Timeout=1");

        var exception = await Should.ThrowAsync<SqliteException>(() => context.Database.BeginTransactionAsync(Ct));

        exception.SqliteErrorCode.ShouldBe(5);
        Gate.Holder.ShouldBeNull();
    }

    [TimedFact]
    public async Task SaveChangesAsync_GateHeldPastTheCommandTimeout_FailsAsABusyDatabase()
    {
        await using var holder = Gated();
        await using var transaction = await holder.Database.BeginTransactionAsync(Ct);
        await using var writer = Gated($"Data Source={File};Default Timeout=1");
        writer.Set<RateLimitBucket>().Add(Bucket("times-out"));

        var exception = await Should.ThrowAsync<Exception>(() => writer.SaveChangesAsync(Ct));

        new SqliteExceptionClassifier().IsTransientDeadlock(exception).ShouldBeTrue(exception.ToString());
        Gate.IsHeldBy(holder.Database.GetDbConnection()).ShouldBeTrue();
    }

    [TimedFact]
    public async Task SaveChangesAsync_InsideTheContextsOwnTransaction_DoesNotWaitForItself()
    {
        await using var context = Gated();
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        context.Set<RateLimitBucket>().Add(Bucket("reentrant"));

        var saving = context.SaveChangesAsync(Ct);

        (await saving.WaitAsync(TimeSpan.FromSeconds(2), Ct)).ShouldBe(1);
    }

    [TimedFact]
    public async Task RunUnderTransactionLockAsync_SameKeyHeldInTheProcess_ReturnsFalseAtOnce()
    {
        var queries = Queries();
        var barrier = new BarrierSignal();
        await using var holderContext = Gated();
        var holding = queries.RunUnderTransactionLockAsync(
            holderContext,
            "warp:metric-board",
            async (_, ct) =>
            {
                barrier.Running.Release();
                await barrier.CanFinish.WaitAsync(ct);

                return 1;
            },
            Ct);
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue();
        await using var context = Gated();

        var outcome = await queries.RunUnderTransactionLockAsync(context, "warp:metric-board", (_, _) => Task.FromResult(2), Ct);

        outcome.LockHeld.ShouldBeFalse();
        barrier.CanFinish.Release();
        (await holding).ShouldBe((true, 1));
    }

    [TimedFact]
    public async Task RunUnderTransactionLockAsync_ADifferentWriterHoldsTheGate_WaitsForItAndRuns()
    {
        // The lost wake: a server task run through the rolling-deploy lock while a claim or a flush was writing used to
        // be told "held" and skipped. Unrelated write traffic is waited for, never reported as the lock.
        await using var writer = Gated();
        await using var transaction = await writer.Database.BeginTransactionAsync(Ct);
        await using var context = Gated();

        var running = Queries().RunUnderTransactionLockAsync(context, "warp:task:Orchestration", (_, _) => Task.FromResult(7), Ct);

        running.IsCompleted.ShouldBeFalse();
        await transaction.CommitAsync(Ct);
        (await running).ShouldBe((true, 7));
    }

    [TimedFact]
    public void CommandFailed_ACommandThatLostItsConnection_StillReleasesTheGateItTook()
    {
        using var connection = new SqliteConnection(ConnectionString);
        using var command = new SqliteCommand("UPDATE \"Job\" SET \"Queue\" = 'x'", connection);
        SqliteWriteGateInterceptor.Instance.NonQueryExecuting(command, null!, default);
        Gate.Holder.ShouldBeSameAs(connection);
        command.Connection = null;

        SqliteWriteGateInterceptor.Instance.CommandFailed(command, null!);

        Gate.Holder.ShouldBeNull();
    }

    private static RateLimitBucket Bucket(string name) => new() { Name = name, WindowStartUtc = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };

    private SqliteWarpSqlQueries<TestContext> Queries()
    {
        using var context = Gated();

        return new SqliteWarpSqlQueries<TestContext>(Warp.Core.Data.Queries.WarpJobTableNames.FromModel(context.Model));
    }

    private TestContext Gated(string? connectionString = null, GateObserver? observer = null)
    {
        var builder = new DbContextOptionsBuilder<TestContext>()
            .UseSqlite(connectionString ?? ConnectionString)
            .AddInterceptors(SqliteWriteGateInterceptor.Instance);
        if (observer is not null)
        {
            builder.AddInterceptors(observer);
        }

        return new TestContext(builder.Options, schema: null);
    }

    private async Task SeedJobsAsync(int count)
    {
        await using var context = Gated();
        context.Set<Job>().AddRange(Enumerable.Range(0, count).Select(_ =>
            new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Enqueued,
                Queue = "default",
                Type = "t",
                Message = "{}",
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
            }));
        await context.SaveChangesAsync(Ct);
    }

    // Runs after the gate interceptor (registered second): records whether the gate was held while a command ran, and,
    // given a connection string, whether SQLite still held its write lock when the gate's reader events had run.
    private sealed class GateObserver(SqliteWriteGate gate, string? connectionString = null) : DbCommandInterceptor
    {
        public bool? HeldWhileExecuting { get; private set; }

        public bool? ReleasedWhileSqliteLocked { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            HeldWhileExecuting = gate.Holder is not null;

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            HeldWhileExecuting = gate.Holder is not null;

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult> DataReaderClosingAsync(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            Observe();

            return ValueTask.FromResult(result);
        }

        public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            Observe();

            return result;
        }

        // A native BEGIN IMMEDIATE has no busy wait: SQLITE_BUSY at once means another connection holds the write lock.
        private void Observe()
        {
            if (connectionString is null || ReleasedWhileSqliteLocked is not null || gate.Holder is not null)
            {
                return;
            }

            using var probe = new SqliteConnection(connectionString);
            probe.Open();
            var begun = raw.sqlite3_exec(probe.Handle, "BEGIN IMMEDIATE");
            if (begun == raw.SQLITE_OK)
            {
                raw.sqlite3_exec(probe.Handle, "ROLLBACK");
            }

            ReleasedWhileSqliteLocked = begun == raw.SQLITE_BUSY;
        }
    }
}
