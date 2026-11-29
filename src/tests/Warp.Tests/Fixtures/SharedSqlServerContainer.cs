using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace Warp.Tests.Fixtures;

// Process-wide shared MsSqlContainer. xUnit parallelizes across collection fixtures, so
// without this each SqlServer* fixture would boot its own SQL Server (~2GB RSS each). On a
// resource-constrained CI runner that starves every test of CPU/IO and causes flaky time-
// sensitive tests. Each fixture now creates its own uniquely-named database on the single
// shared instance, so DB-level isolation is preserved.
//
// The container is not explicitly disposed — Testcontainers' Ryuk reaper cleans it up when
// the test process exits. This mirrors the original per-fixture behavior under dotnet test.
internal static class SharedSqlServerContainer
{
    private const int DatabaseInUse = 3702;

    // CREATE/DROP DATABASE from master lock shared system metadata, so fixtures creating and dropping their
    // databases in parallel can deadlock each other; the victim's batch is rolled back and safe to run again.
    private const int DeadlockVictim = 1205;
    private const int MaxAttempts = 5;

    // Held so the container object is kept alive for the process lifetime. Testcontainers'
    // Ryuk daemon reaps the Docker container on process exit; we only need to stop this
    // field from being eligible for GC while tests are still running.
#pragma warning disable IDE0052, S4487
    private static MsSqlContainer? _container;
#pragma warning restore IDE0052, S4487
    private static string? _masterConnectionString;
    private static readonly SemaphoreSlim _initLock = new(1, 1);

    public static async Task<string> CreateDatabaseAsync(string databaseName, bool enableServiceBroker, CancellationToken ct)
    {
        var masterConn = await EnsureContainerAsync(ct);

        await using var conn = new SqlConnection(masterConn);
        await conn.OpenAsync(ct);

        // Database names can't be parameterized in T-SQL DDL; each caller passes a literal
        // from our own fixture code, so no injection risk. Using IF DB_ID IS NULL keeps the
        // call idempotent for repeated test-host invocations while the container persists.
        var brokerStmt = enableServiceBroker
            ? $"ALTER DATABASE [{databaseName}] SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE;"
            : string.Empty;

        await using var cmd = new SqlCommand(
            $@"IF DB_ID('{databaseName}') IS NULL EXEC('CREATE DATABASE [{databaseName}]');
               {brokerStmt}",
            conn);
        await ExecuteWithRetryAsync(cmd, "CreateDatabaseAsync", databaseName, x => x == DeadlockVictim, ct);

        return new SqlConnectionStringBuilder(masterConn) { InitialCatalog = databaseName }.ConnectionString;
    }

    // Sibling to CreateDatabaseAsync — releases the per-fixture database when the class
    // fixture is disposed. SET SINGLE_USER WITH ROLLBACK IMMEDIATE kills any sessions still
    // connected to the DB (the SQL Server analogue of PG's WITH (FORCE)); the subsequent
    // DROP runs cleanly. Same hygiene as the PG container — see SqlServerClassFixture.
    //
    // The sessions are KILLed explicitly first, and that is the difference between 3 seconds and 50 ms
    // per test class. A class always leaves at least one idle pooled connection on its database
    // (ClearPool on the fixture's connection string does not close it, and cannot reach the pools
    // WarpTestServer creates under its own Application Name), and SET SINGLE_USER WITH ROLLBACK IMMEDIATE
    // takes a flat ~3,000 ms to force even one idle session off. Measured with one idle pooled
    // connection: 3,013 ms for the ALTER as it was, 12 ms after the KILL (which itself takes ~5 ms).
    // With 212 database test classes that was about ten minutes of thread time per SQL Server run.
    // SINGLE_USER stays as the backstop against a session that connects between the KILL and the DROP.
    public static async Task DropDatabaseAsync(string databaseName, CancellationToken ct)
    {
        var masterConn = await EnsureContainerAsync(ct);

        await using var conn = new SqlConnection(masterConn);
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(
            $@"IF DB_ID('{databaseName}') IS NOT NULL
               BEGIN
                   -- Each session is checked again, by its id AND its login time, just before its KILL. The list
                   -- is read while the fixture's pool is being cleared, so its sessions are ending at that moment,
                   -- and SQL Server gives a freed session id to the next login straight away: killing the ids as
                   -- read killed another test class's fresh connection ('Connection was terminated' in a webhook
                   -- handler and in a fixture's setup on CI). A session that has ended, or whose id is now
                   -- someone else's, fails the check. The TRY still covers a session that ends at the KILL itself.
                   DECLARE @sessions TABLE (session_id int NOT NULL, login_time datetime NOT NULL);
                   INSERT INTO @sessions (session_id, login_time)
                   SELECT session_id, login_time
                   FROM sys.dm_exec_sessions
                   WHERE database_id = DB_ID('{databaseName}') AND session_id <> @@SPID;

                   DECLARE @id int, @login datetime, @kill nvarchar(50);
                   WHILE EXISTS (SELECT 1 FROM @sessions)
                   BEGIN
                       SELECT TOP (1) @id = session_id, @login = login_time FROM @sessions ORDER BY session_id;
                       DELETE FROM @sessions WHERE session_id = @id;
                       IF EXISTS (
                           SELECT 1
                           FROM sys.dm_exec_sessions
                           WHERE session_id = @id AND login_time = @login AND database_id = DB_ID('{databaseName}'))
                       BEGIN
                           SET @kill = N'KILL ' + CAST(@id AS nvarchar(10));
                           BEGIN TRY EXEC(@kill); END TRY BEGIN CATCH END CATCH;
                       END
                   END

                   ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                   DROP DATABASE [{databaseName}];
               END",
            conn);

        // SINGLE_USER frees the database for ONE connection, and this batch runs from master, so the slot is
        // open to whoever connects first: a pool of a server that is still stopping reconnected between the
        // ALTER and the DROP on CI ("Cannot drop database ... because it is currently in use", error 3702).
        // Running the batch again KILLs that session too. Each attempt follows the last at once; the race
        // needs a reconnect inside a few milliseconds, so it does not repeat.
        // A deadlock with another fixture's CREATE/DROP DATABASE (1205) is retried the same way.
        await ExecuteWithRetryAsync(cmd, "DropDatabaseAsync", databaseName, x => x is DatabaseInUse or DeadlockVictim, ct);
    }

    // Both batches are idempotent (IF DB_ID guards), so running one again after a retryable error is safe.
    private static async Task ExecuteWithRetryAsync(
        SqlCommand cmd,
        string operation,
        string databaseName,
        Func<int, bool> retryable,
        CancellationToken ct)
    {
        for (var attempt = 1; attempt < MaxAttempts; attempt++)
        {
            try
            {
                await cmd.ExecuteNonQueryAsync(ct);

                return;
            }
            catch (SqlException e) when (retryable(e.Number))
            {
                TestLifecycleTrace.Record($"{operation}: {databaseName} error {e.Number}, attempt {attempt}");
            }
        }

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string> EnsureContainerAsync(CancellationToken ct)
    {
        if (_masterConnectionString != null)
        {
            return _masterConnectionString;
        }

        await _initLock.WaitAsync(ct);
        try
        {
            if (_masterConnectionString == null)
            {
                // WARP_TEST_SQLSERVER_IMAGE pins the server version (CI runs the suite once per supported
                // SQL Server version); a local run keeps the default.
                var container = new MsSqlBuilder()
                    .WithImage(Environment.GetEnvironmentVariable("WARP_TEST_SQLSERVER_IMAGE") is { Length: > 0 } image ? image : "mcr.microsoft.com/mssql/server:2022-latest")
                    .Build();
                await container.StartAsync(ct);
                _container = container;
                _masterConnectionString = container.GetConnectionString() + ";Encrypt=False;";
            }

            return _masterConnectionString;
        }
        finally
        {
            _initLock.Release();
        }
    }
}
