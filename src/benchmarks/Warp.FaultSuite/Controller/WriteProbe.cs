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
/// being written right now.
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

    private readonly NpgsqlConnection _connection;
    private readonly string _jobs;
    private readonly string _holder;

    private WriteProbe(NpgsqlConnection connection, string jobs, string holder)
    {
        _connection = connection;
        _jobs = jobs;
        _holder = holder;
    }

    public static async Task<WriteProbe> OpenAsync(string connectionString, FaultContext context)
    {
        var job = Table<Job>(context);
        var task = Table<ClusterTask>(context);
        var server = Table<Server>(context);
        var jobs = $"""
            {Epoch}
            SELECT x."{job.Column(nameof(Job.Id))}"
            FROM {job.Name} x, epoch
            WHERE x."{job.Column(nameof(Job.Kind))}" = @kind
              AND x."{job.Column(nameof(Job.CurrentState))}" = @state
              AND {InProgress}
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

        return new WriteProbe(connection, jobs, holder);
    }

    /// <summary>
    /// Rows of <paramref name="kind"/> whose committed state is <paramref name="state"/> and that an open transaction
    /// has written (or locked to write): a router's claimed messages read Enqueued, a finalizing pass's parents
    /// Processing, an activating pass's jobs Scheduled. Also returns who holds <paramref name="task"/>'s lease at that
    /// moment (server name), or null.
    /// </summary>
    public async Task<(IReadOnlyList<Guid> Ids, string? Holder)> InFlightAsync(string task, JobKind kind, State state)
    {
        await using var batch = new NpgsqlBatch(_connection);
        var rows = new NpgsqlBatchCommand(_jobs);
        rows.Parameters.AddWithValue("kind", (int)kind);
        rows.Parameters.AddWithValue("state", (int)state);
        batch.BatchCommands.Add(rows);
        batch.BatchCommands.Add(HolderCommand(task));
        await using var reader = await batch.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }

        return (ids, await ReadHolderAsync(reader));
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    private static async Task<string?> ReadHolderAsync(NpgsqlDataReader reader)
    {
        await reader.NextResultAsync();

        return await reader.ReadAsync() ? reader.GetString(0) : null;
    }

    private NpgsqlBatchCommand HolderCommand(string task)
    {
        var command = new NpgsqlBatchCommand(_holder);
        command.Parameters.AddWithValue("task", task);

        return command;
    }

    private static (string Name, Func<string, string> Column) Table<T>(DbContext context)
    {
        var entity = context.Model.FindEntityType(typeof(T)) ?? throw new InvalidOperationException($"No {typeof(T).Name} entity in the model.");
        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        var name = entity.GetSchema() is { } schema ? $"\"{schema}\".\"{table.Name}\"" : $"\"{table.Name}\"";

        return (name, property => entity.FindProperty(property)!.GetColumnName(table)!);
    }
}
