using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;

namespace Warp.FaultSuite.Controller;

/// <summary>
/// Sees, from outside, the rows an open transaction has written and not committed: the moment a server task is
/// inside its unit of work. It reads the database's own bookkeeping, never Warp's, so the moment needs no hook in
/// the library. On PostgreSQL a row an open transaction updated or locked still shows its old version to other
/// sessions, with that transaction's id in <c>xmax</c>; a row whose <c>xmax</c> transaction is still in progress is
/// being written right now. On SQL Server a row another transaction holds is the one a read that skips locked rows
/// (<c>READPAST</c>) does not see and a read that ignores locks (<c>NOLOCK</c>) does. A held job row's committed state, and a
/// recurring definition's committed next run, are read under snapshot isolation, which the trial database allows (Warp's
/// own sessions never ask for it): what <c>NOLOCK</c> sees of a row being written is the pass's new value.
/// </summary>
public sealed class WriteProbe : IAsyncDisposable
{
    // xmax is a 32-bit id and may name a subtransaction (EF saves inside a savepoint when a transaction is open), so it
    // is not matched against the sessions' top-level ids: it is widened with the current epoch and its own status asked
    // for. A trial's database is fresh, so every id in it is of the current epoch.
    private const string InProgress = """
        x.xmax <> '0'::xid
          AND pg_xact_status((epoch.base | x.xmax::text::bigint)::text::xid8) = 'in progress'
        """;

    private const string Epoch = "WITH epoch AS (SELECT (pg_snapshot_xmax(pg_current_snapshot())::text::bigint >> 32) << 32 AS base)";

    private readonly DbConnection _connection;
    private readonly string _jobs;
    private readonly string _recurring;
    private readonly string _holder;

    private WriteProbe(DbConnection connection, string jobs, string recurring, string holder)
    {
        _connection = connection;
        _jobs = jobs;
        _recurring = recurring;
        _holder = holder;
    }

    public static async Task<WriteProbe> OpenAsync(string connectionString, FaultContext context)
    {
        var job = Table<Job>(context);
        var recurring = Table<RecurringJob>(context);
        var task = Table<ClusterTask>(context);
        var server = Table<Server>(context);
        if (SuiteProvider.Of(connectionString) == SuiteProviderKind.SqlServer)
        {
            return await OpenSqlServerAsync(connectionString, job, recurring, task, server);
        }

        var jobs = $"""
            {Epoch}
            SELECT x."{job.Column(nameof(Job.Id))}"
            FROM {job.Name} x, epoch
            WHERE x."{job.Column(nameof(Job.Kind))}" = @kind
              AND x."{job.Column(nameof(Job.CurrentState))}" = @state
              AND {InProgress}
            """;
        var definitions = $"""
            {Epoch}
            SELECT x."{recurring.Column(nameof(RecurringJob.Id))}", x."{recurring.Column(nameof(RecurringJob.NextExecution))}"
            FROM {recurring.Name} x, epoch
            WHERE {InProgress}
            """;
        // Read in the same round trip as the rows, so the server to kill is known the moment the rows are seen.
        var holder = $"""
            SELECT s."{server.Column(nameof(Server.ServerName))}"
            FROM {task.Name} t
            JOIN {server.Name} s ON s."{server.Column(nameof(Server.Id))}" = t."{task.Column(nameof(ClusterTask.ClaimedBy))}"
            WHERE t."{task.Column(nameof(ClusterTask.Name))}" = @task
              AND t."{task.Column(nameof(ClusterTask.LeaseUntil))}" > now()
            """;
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        return new WriteProbe(connection, jobs, definitions, holder);
    }

    /// <summary>
    /// Rows of <paramref name="kind"/> whose committed state is <paramref name="state"/> and that an open transaction
    /// has written (or locked to write): a router's claimed messages read Enqueued, a finalizing pass's parents
    /// Processing, an activating pass's jobs Scheduled. Also returns who holds <paramref name="task"/>'s lease at that
    /// moment (server name), or null.
    /// </summary>
    public async Task<(IReadOnlyList<Guid> Ids, string? Holder)> InFlightAsync(string task, JobKind kind, State state)
    {
        await using var command = Command($"{_jobs};\n{_holder}", task);
        Add(command, "kind", (int)kind);
        Add(command, "state", (int)state);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }

        return (ids, await ReadHolderAsync(reader));
    }

    /// <summary>Recurring definitions an open transaction is rewriting (a scheduler pass firing them), with their committed next run.</summary>
    public async Task<(IReadOnlyList<(int Id, DateTime? NextExecution)> Rows, string? Holder)> InFlightDefinitionsAsync(string task)
    {
        await using var command = Command($"{_recurring};\n{_holder}", task);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(int Id, DateTime? NextExecution)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetInt32(0), await reader.IsDBNullAsync(1) ? null : DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc)));
        }

        return (rows, await ReadHolderAsync(reader));
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    private static async Task<string?> ReadHolderAsync(DbDataReader reader)
    {
        await reader.NextResultAsync();

        return await reader.ReadAsync() ? reader.GetString(0) : null;
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static async Task<WriteProbe> OpenSqlServerAsync(
        string connectionString,
        (string Name, Func<string, string> Column) job,
        (string Name, Func<string, string> Column) recurring,
        (string Name, Func<string, string> Column) task,
        (string Name, Func<string, string> Column) server)
    {
        // NOLOCK shows a row being written with its new state, so the held rows are found by kind and their committed
        // state is then read in a snapshot transaction, as for definitions below. NOLOCK can read a row twice while a
        // page splits: the table variables have no key and are read through IN.
        var jobs = $"""
            SET NOCOUNT ON;
            DECLARE @held TABLE (id uniqueidentifier);
            INSERT INTO @held
            SELECT x."{job.Column(nameof(Job.Id))}" FROM {job.Name} x WITH (NOLOCK)
            WHERE x."{job.Column(nameof(Job.Kind))}" = @kind
            EXCEPT
            SELECT x."{job.Column(nameof(Job.Id))}" FROM {job.Name} x WITH (READCOMMITTEDLOCK, READPAST)
            WHERE x."{job.Column(nameof(Job.Kind))}" = @kind;
            SET TRANSACTION ISOLATION LEVEL SNAPSHOT;
            BEGIN TRANSACTION;
            SELECT x."{job.Column(nameof(Job.Id))}"
            FROM {job.Name} x
            WHERE x."{job.Column(nameof(Job.Id))}" IN (SELECT id FROM @held)
              AND x."{job.Column(nameof(Job.CurrentState))}" = @state;
            COMMIT TRANSACTION;
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED
            """;
        // The rows being written are found as for jobs; their committed next run is then read in a snapshot transaction.
        // A pass that commits between the two reads shows its new value: that instant is the only window.
        var definitions = $"""
            SET NOCOUNT ON;
            DECLARE @written TABLE (id int);
            INSERT INTO @written
            SELECT x."{recurring.Column(nameof(RecurringJob.Id))}" FROM {recurring.Name} x WITH (NOLOCK)
            WHERE x."{recurring.Column(nameof(RecurringJob.Id))}" NOT IN
              (SELECT y."{recurring.Column(nameof(RecurringJob.Id))}" FROM {recurring.Name} y WITH (READCOMMITTEDLOCK, READPAST));
            SET TRANSACTION ISOLATION LEVEL SNAPSHOT;
            BEGIN TRANSACTION;
            SELECT x."{recurring.Column(nameof(RecurringJob.Id))}", x."{recurring.Column(nameof(RecurringJob.NextExecution))}"
            FROM {recurring.Name} x
            WHERE x."{recurring.Column(nameof(RecurringJob.Id))}" IN (SELECT id FROM @written);
            COMMIT TRANSACTION;
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED
            """;

        // NOLOCK: the scheduler holds the lease row while it renews it, and who holds it is all this needs.
        var holder = $"""
            SELECT s."{server.Column(nameof(Server.ServerName))}"
            FROM {task.Name} t WITH (NOLOCK)
            JOIN {server.Name} s WITH (NOLOCK) ON s."{server.Column(nameof(Server.Id))}" = t."{task.Column(nameof(ClusterTask.ClaimedBy))}"
            WHERE t."{task.Column(nameof(ClusterTask.Name))}" = @task
              AND t."{task.Column(nameof(ClusterTask.LeaseUntil))}" > SYSUTCDATETIME()
            """;
        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        return new WriteProbe(connection, jobs, definitions, holder);
    }

    private DbCommand Command(string sql, string task)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        Add(command, "task", task);

        return command;
    }

    internal static (string Name, Func<string, string> Column) Table<T>(DbContext context)
    {
        var entity = context.Model.FindEntityType(typeof(T)) ?? throw new InvalidOperationException($"No {typeof(T).Name} entity in the model.");
        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        var name = entity.GetSchema() is { } schema ? $"\"{schema}\".\"{table.Name}\"" : $"\"{table.Name}\"";

        return (name, property => entity.FindProperty(property)!.GetColumnName(table)!);
    }
}
