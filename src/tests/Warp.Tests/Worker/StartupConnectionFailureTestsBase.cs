using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Warp.Core;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker;

namespace Warp.Tests.Worker;

/// <summary>
/// How <see cref="WarpStartupGate"/> classifies what the real providers throw, on both databases: a database that
/// cannot be reached is retried under <see cref="WarpConfiguration.RequireDatabaseAtStartup"/> = false; one that
/// answers with an error (a wrong password, a missing table) is not, so startup still fails as before.
/// </summary>
[GenerateDatabaseTests]
public abstract class StartupConnectionFailureTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected StartupConnectionFailureTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task IsDatabaseUnavailable_NothingListensOnThePort_IsTrue()
    {
        SqliteSkip.When(_fixture, "a file database has no port; its unreachable case is IsDatabaseUnavailable_SqliteFileInAMissingDirectory_IsTrue");

        var error = await OpenAsync(x => x.WithPort(1));

        Gate().IsDatabaseUnavailable(error).ShouldBeTrue(error.ToString());
    }

    [TimedFact]
    public async Task IsDatabaseUnavailable_WrongPassword_IsFalse()
    {
        SqliteSkip.When(_fixture, "a file database has no login");

        var error = await OpenAsync(x => x.WithPassword("not-the-password"));

        Gate().IsDatabaseUnavailable(error).ShouldBeFalse(error.ToString());
    }

    // A login the server refuses (SQL Server 18456, PostgreSQL 28P01) is not retried by the finalizing write either:
    // it does not fix itself.
    [TimedFact]
    public async Task FinalizingWriteIsTransient_WrongPassword_IsFalse()
    {
        SqliteSkip.When(_fixture, "a file database has no login");

        var error = await OpenAsync(x => x.WithPassword("not-the-password"));

        FinalizingWriteRetry.IsTransient(Classifier(), error).ShouldBeFalse(error.ToString());
    }

    // A server that goes away with a statement in flight closes the connection (on SQL Server, the asynchronous path:
    // number 0, class 20, "(provider: TCP Provider, error: 2 - Connection was terminated)", nothing below).
    [TimedFact]
    public async Task FinalizingWriteIsTransient_TheServerClosesTheConnectionMidStatement_IsTrue()
    {
        SqliteSkip.When(_fixture, "a file database has no connection to close");

        var (host, port) = Endpoint();
        await using var relay = new StatementCuttingRelay(host, port);
        await using var connection = Connection(x => x.WithHost("127.0.0.1").WithPort(relay.Port));
        await connection.OpenAsync(Xunit.TestContext.Current.CancellationToken);
        relay.Arm();
        await using var command = connection.CreateCommand();
        command.CommandText = IsPostgreSql() ? "SELECT pg_sleep(10)" : "WAITFOR DELAY '00:00:10'";
        var running = command.ExecuteNonQueryAsync(Xunit.TestContext.Current.CancellationToken);
        await relay.StatementSent;

        await relay.CloseClientSideAsync();
        var error = await Should.ThrowAsync<Exception>(() => running);

        FinalizingWriteRetry.IsTransient(Classifier(), error).ShouldBeTrue(error.ToString());
    }

    // The server ends the session under a running statement (SQL Server KILL: 596, class 21; PostgreSQL
    // pg_terminate_backend: 57P01), as a server going down does.
    [TimedFact]
    public async Task FinalizingWriteIsTransient_TheServerEndsTheSession_IsTrue()
    {
        SqliteSkip.When(_fixture, "a file database has no session to end");

        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var victim = Connection(x => x);
        await victim.OpenAsync(ct);
        var session = Convert.ToInt32(await ScalarAsync(victim, IsPostgreSql() ? "SELECT pg_backend_pid()" : "SELECT CAST(@@SPID AS int)"), System.Globalization.CultureInfo.InvariantCulture);
        await using var command = victim.CreateCommand();
        command.CommandText = IsPostgreSql() ? "SELECT pg_sleep(10)" : "WAITFOR DELAY '00:00:10'";
        var running = command.ExecuteNonQueryAsync(ct);
        await using var admin = Connection(x => x);
        await admin.OpenAsync(ct);
        var isRunning = IsPostgreSql()
            ? $"SELECT COUNT(*) FROM pg_stat_activity WHERE pid = {session} AND state = 'active'"
            : $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {session}";
        while (Convert.ToInt32(await ScalarAsync(admin, isRunning), System.Globalization.CultureInfo.InvariantCulture) == 0)
        {
            ct.ThrowIfCancellationRequested();
        }

        await ScalarAsync(admin, IsPostgreSql() ? $"SELECT pg_terminate_backend({session})" : $"KILL {session}");
        var error = await Should.ThrowAsync<Exception>(() => running);

        FinalizingWriteRetry.IsTransient(Classifier(), error).ShouldBeTrue(error.ToString());
    }

    // SqlClient reports a server certificate it does not trust as class 20 (Mandatory: an AuthenticationException
    // below; Strict: an IOException, number 0, no SNI part). A configuration error: startup fails, it does not wait.
    [TimedTheory]
    [InlineData("Mandatory")]
    [InlineData("Strict")]
    public async Task IsDatabaseUnavailable_UntrustedServerCertificate_IsFalse(string encrypt)
    {
        Assert.SkipWhen(_fixture is SqliteClassFixture || IsPostgreSql(), "SqlClient's TLS validation; the test container's certificate is self-signed");

        var error = await OpenAsync(x => x.WithEncrypt(encrypt));

        Gate().IsDatabaseUnavailable(error).ShouldBeFalse(error.ToString());
    }

    // SQLite's "cannot be reached": a real open, read-write, of a file whose directory does not exist (SQLITE_CANTOPEN).
    [TimedFact]
    public async Task IsDatabaseUnavailable_SqliteFileInAMissingDirectory_IsTrue()
    {
        Assert.SkipUnless(_fixture is SqliteClassFixture, "a SQLite file path; the server databases' unreachable case is IsDatabaseUnavailable_NothingListensOnThePort_IsTrue");

        var missing = Path.Combine(Path.GetTempPath(), "warp-tests", $"missing_{Guid.NewGuid():N}", "warp.db");
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={missing};Mode=ReadWrite;Pooling=False");
        var error = await Should.ThrowAsync<Exception>(() => connection.OpenAsync(Xunit.TestContext.Current.CancellationToken));

        Gate().IsDatabaseUnavailable(error).ShouldBeTrue(error.ToString());
    }

    [TimedFact]
    public async Task IsDatabaseUnavailable_StatementTheDatabaseRejects_IsFalse()
    {
        await using var context = _fixture.CreateContext();
        var error = await Should.ThrowAsync<Exception>(() =>
            context.Database.ExecuteSqlRawAsync("SELECT missing_column FROM missing_table_for_startup_test", Xunit.TestContext.Current.CancellationToken));

        Gate().IsDatabaseUnavailable(error).ShouldBeFalse(error.ToString());
    }

    private bool IsPostgreSql()
    {
        using var context = _fixture.CreateContext();

        return context.Database.IsNpgsql();
    }

    private Warp.Core.Data.IDatabaseExceptionClassifier Classifier()
    {
        using var context = _fixture.CreateContext();

        return TestTasks.ClassifierFor(context);
    }

    private WarpStartupGate Gate() =>
        new(
            Microsoft.Extensions.Options.Options.Create(new WarpConfiguration { RequireDatabaseAtStartup = false }),
            TimeProvider.System,
            [],
            Classifier());

    private static async Task<object?> ScalarAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        return await command.ExecuteScalarAsync(Xunit.TestContext.Current.CancellationToken);
    }

    private string OriginalConnectionString()
    {
        using var context = _fixture.CreateContext();

        return context.Database.GetConnectionString()!;
    }

    // The fixture server's host and port, for a relay in front of it.
    private (string Host, int Port) Endpoint()
    {
        if (IsPostgreSql())
        {
            var builder = new NpgsqlConnectionStringBuilder(OriginalConnectionString());

            return (builder.Host!, builder.Port);
        }

        var parts = new SqlConnectionStringBuilder(OriginalConnectionString()).DataSource.Replace("tcp:", string.Empty, StringComparison.Ordinal).Split(',');

        return (parts[0], parts.Length > 1 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 1433);
    }

    // A bare, unopened connection to the fixture's server with settings changed.
    private DbConnection Connection(Func<ConnectionChange, ConnectionChange> change)
    {
        var original = OriginalConnectionString();
        var wanted = change(new ConnectionChange());

        return IsPostgreSql()
            ? new NpgsqlConnection(wanted.ApplyTo(new NpgsqlConnectionStringBuilder(original) { Pooling = false, Timeout = 3 }))
            : new SqlConnection(wanted.ApplyTo(new SqlConnectionStringBuilder(original) { Pooling = false, ConnectTimeout = 3, ConnectRetryCount = 0 }));
    }

    // Opens a bare connection to the fixture's server with one setting changed, and returns what it threw.
    private async Task<Exception> OpenAsync(Func<ConnectionChange, ConnectionChange> change)
    {
        await using var connection = Connection(change);

        return await Should.ThrowAsync<Exception>(() => connection.OpenAsync(Xunit.TestContext.Current.CancellationToken));
    }

    private sealed record ConnectionChange(int? Port = null, string? Password = null, string? Host = null, string? Encrypt = null)
    {
        public ConnectionChange WithPort(int port) => this with { Port = port };

        public ConnectionChange WithPassword(string password) => this with { Password = password };

        public ConnectionChange WithHost(string host) => this with { Host = host };

        // SQL Server only: Encrypt=Mandatory or Strict with the server's certificate not trusted.
        public ConnectionChange WithEncrypt(string encrypt) => this with { Encrypt = encrypt };

        public string ApplyTo(NpgsqlConnectionStringBuilder builder)
        {
            builder.Host = Host ?? builder.Host;
            builder.Port = Port ?? builder.Port;
            builder.Password = Password ?? builder.Password;

            return builder.ConnectionString;
        }

        public string ApplyTo(SqlConnectionStringBuilder builder)
        {
            if (Port is not null || Host is not null)
            {
                var parts = builder.DataSource.Split(',');
                var host = Host ?? parts[0];
                var port = Port?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? (parts.Length > 1 ? parts[1] : "1433");
                builder.DataSource = $"{host},{port}";
            }

            builder.Password = Password ?? builder.Password;
            if (Encrypt is { } encrypt)
            {
                builder.Encrypt = SqlConnectionEncryptOption.Parse(encrypt);
                builder.TrustServerCertificate = false;
            }

            return builder.ConnectionString;
        }
    }
}
