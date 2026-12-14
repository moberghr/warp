using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Respawn;
using Warp.Core.Interceptors;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Fixtures;

/// <summary>
/// Per-test-class SQLite fixture. Each test class gets its own database FILE in a temporary directory (an
/// in-memory database is private to one connection, and Warp's workers, server tasks and own contexts each open
/// their own), so test classes run fully in parallel. Created with <c>EnsureCreated</c>, which puts it in WAL mode
/// as the provider's startup check requires, from a model with Warp's default schema (SQLite leaves it out of the
/// tables). Tests within a class share the database and rely on Respawn (its SQLite adapter) between tests for
/// isolation: the file is emptied, never deleted, because pooled connections may still hold it open.
/// </summary>
public class SqliteClassFixture : IAsyncLifetime, IDatabaseFixture
{
    private Respawner _respawner = null!;
    private string _connectionString = null!;
    private string _directory = null!;

    public string ConnectionString => _connectionString;

    /// <summary>The database file's full path.</summary>
    public string DatabaseFile { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        // Opt-in: the registry costs a lock per async method, enough to hide the race it is meant to catch. With it on,
        // ten CI attempts in a row were clean; without it, roughly two in five hung.
        if (string.Equals(Environment.GetEnvironmentVariable("WARP_TEST_TRACK_ASYNC"), "1", StringComparison.Ordinal))
        {
            AsyncChain.Track();
        }

        TestLifecycleTrace.Record("SqliteClassFixture.InitializeAsync starting");
        _directory = Path.Combine(Path.GetTempPath(), "warp-tests", $"warp_t_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        DatabaseFile = Path.Combine(_directory, "warp.db");

        // 5 s, as WarpTestServer sets on its context: on SQLite it is also how long a statement waits for the
        // database's write lock. The 30 s default outlasts a test's 10 s budget, so a test stuck behind an open write
        // transaction would still be waiting when the next test's reset needs the lock.
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabaseFile,
            DefaultTimeout = 5,
        }.ConnectionString;

        TestLifecycleTrace.Record("EnsureCreatedAsync starting");
        await using (var context = CreateContext())
        {
            await context.Database.EnsureCreatedAsync(Xunit.TestContext.Current.CancellationToken);
        }

        TestLifecycleTrace.Record("EnsureCreatedAsync returned");

        TestLifecycleTrace.Record("Respawner.CreateAsync starting");
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(Xunit.TestContext.Current.CancellationToken);
        _respawner = await Respawner.CreateAsync(conn, new RespawnerOptions
        {
            DbAdapter = DbAdapter.Sqlite,
        });
        TestLifecycleTrace.Record("Respawner.CreateAsync returned");
    }

    public async Task ResetAsync()
    {
        await RunningTestServers.WaitForAllStoppedAsync(this);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(Xunit.TestContext.Current.CancellationToken);
        await _respawner.ResetAsync(conn);
    }

    // Behind Warp's write gate, as UseSqlite() puts both Warp's own contexts and the application's: the services a test
    // runs on this context (JobCommandService, the server tasks) and an application's own writes are gated in
    // production. Ungated, concurrent writers each wait for SQLite's lock in Microsoft.Data.Sqlite's busy loop (a
    // 150 ms sleep between tries, so one writer per ~150 ms however short each holds it), and 51 of them outlast the
    // 5 s command timeout.
    public TestContext CreateContext() => Create(gated: true);

    // Another process, or a raw connection: not behind this process's write gate.
    public TestContext CreateUngatedContext() => Create(gated: false);

    private TestContext Create(bool gated)
    {
        var builder = new DbContextOptionsBuilder<TestContext>()
            .UseSqlite(_connectionString)
            .AddInterceptors(new SaveChangesConcurrencyTokenInterceptor());
        if (gated)
        {
            builder.AddInterceptors(SqliteWriteGateInterceptor.Instance);
        }

        // Warp's default schema, as a host keeps it: the model carries "warp" and SQLite leaves it out of every statement.
        return new TestContext(builder.Options);
    }

    public async ValueTask DisposeAsync()
    {
        // The class's last test may have timed out with its server still stopping (#364).
        await RunningTestServers.WaitForAllStoppedAsync(this);

        // Pooled connections keep the file (and its -wal / -shm) open; on Windows they cannot be deleted until closed.
        SqliteConnection.ClearPool(new SqliteConnection(_connectionString));

        // The directory holds the database, its WAL and shared-memory files, and the provider's lock directory
        // (<file>.warp-locks). Best effort: a connection something else still holds open must not fail the class.
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException e)
        {
            TestLifecycleTrace.Record($"SqliteClassFixture.DisposeAsync could not delete {_directory}: {e.Message}");
        }
        catch (UnauthorizedAccessException e)
        {
            TestLifecycleTrace.Record($"SqliteClassFixture.DisposeAsync could not delete {_directory}: {e.Message}");
        }
    }
}
