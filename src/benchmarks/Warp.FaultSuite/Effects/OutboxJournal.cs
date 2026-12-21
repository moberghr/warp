using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Warp.FaultSuite.Effects;

/// <summary>What the outbox writer meant to do with one transaction, and what it saw happen.</summary>
public enum OutboxIntent
{
    Commit = 1,
    Rollback = 2,

    /// <summary>Saved, then held open at the gate until the controller opens it (or kills the writer).</summary>
    Hold = 3,
}

/// <summary>One application transaction of the outbox writer: its order, its job, and how it ended, as the writer saw it.</summary>
public sealed record OutboxEntry(Guid OrderId, Guid JobId, OutboxIntent Intent, int ProcessId, string? Outcome);

/// <summary>
/// The outbox writer's own journal, a table of its own in the trial's effect store file (outside the database under
/// test), apart from handler attempts so the ledger never reads it as one. The writer records a transaction after its
/// save and before it ends, and again once it knows the outcome.
/// </summary>
public sealed class OutboxJournal
{
    public const string Committed = "committed";
    public const string RolledBack = "rolled-back";

    private readonly string _connectionString;

    public OutboxJournal(string path)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
    }

    public async Task EnsureCreatedAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS outbox_entry (
                order_id TEXT PRIMARY KEY,
                job_id TEXT NOT NULL,
                intent INTEGER NOT NULL,
                pid INTEGER NOT NULL,
                staged_at TEXT NOT NULL,
                outcome TEXT NULL);
            """;
        await command.ExecuteNonQueryAsync();
    }

    public async Task StagedAsync(Guid orderId, Guid jobId, OutboxIntent intent)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO outbox_entry (order_id, job_id, intent, pid, staged_at) VALUES ($o, $j, $i, $p, $s)";
        command.Parameters.AddWithValue("$o", orderId.ToString());
        command.Parameters.AddWithValue("$j", jobId.ToString());
        command.Parameters.AddWithValue("$i", (int)intent);
        command.Parameters.AddWithValue("$p", Environment.ProcessId);
        command.Parameters.AddWithValue("$s", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync();
    }

    public async Task EndedAsync(Guid orderId, string outcome)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE outbox_entry SET outcome = $c WHERE order_id = $o";
        command.Parameters.AddWithValue("$o", orderId.ToString());
        command.Parameters.AddWithValue("$c", outcome);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<OutboxEntry>> ReadAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT order_id, job_id, intent, pid, outcome FROM outbox_entry";
        await using var reader = await command.ExecuteReaderAsync();
        var entries = new List<OutboxEntry>();
        while (await reader.ReadAsync())
        {
            entries.Add(new OutboxEntry(
                Guid.Parse(reader.GetString(0)),
                Guid.Parse(reader.GetString(1)),
                (OutboxIntent)reader.GetInt32(2),
                reader.GetInt32(3),
                await reader.IsDBNullAsync(4) ? null : reader.GetString(4)));
        }

        return entries;
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();

        return connection;
    }
}
