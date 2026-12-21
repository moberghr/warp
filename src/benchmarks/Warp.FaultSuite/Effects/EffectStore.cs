using System.Globalization;
using Microsoft.Data.Sqlite;
using Warp.FaultSuite.Ledger;

namespace Warp.FaultSuite.Effects;

/// <summary>
/// The external record of handler attempts: a SQLite file in the trial's folder, written by every worker
/// process directly, outside Warp and outside the database under test, so a fault on either cannot take it down
/// with them. A handler records its start durably before it does anything else, and its finish last.
/// </summary>
public sealed class EffectStore
{
    private readonly string _connectionString;

    public EffectStore(string path)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,

            // Seconds a write waits for another process's write lock before failing.
            DefaultTimeout = 30,
        }.ToString();
    }

    public void Initialize()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS attempt (
                attempt_id TEXT PRIMARY KEY,
                job_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                pid INTEGER NOT NULL,
                started_at TEXT NOT NULL,
                finished_at TEXT NULL);
            CREATE INDEX IF NOT EXISTS attempt_job ON attempt (job_id);
            """;
        command.ExecuteNonQuery();
    }

    public async Task RecordStartAsync(Guid jobId, Guid attemptId, string kind)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO attempt (attempt_id, job_id, kind, pid, started_at) VALUES ($a, $j, $k, $p, $s)";
        command.Parameters.AddWithValue("$a", attemptId.ToString());
        command.Parameters.AddWithValue("$j", jobId.ToString());
        command.Parameters.AddWithValue("$k", kind);
        command.Parameters.AddWithValue("$p", Environment.ProcessId);
        command.Parameters.AddWithValue("$s", Stamp(DateTime.UtcNow));
        await command.ExecuteNonQueryAsync();
    }

    public async Task RecordFinishAsync(Guid attemptId)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE attempt SET finished_at = $f WHERE attempt_id = $a";
        command.Parameters.AddWithValue("$a", attemptId.ToString());
        command.Parameters.AddWithValue("$f", Stamp(DateTime.UtcNow));
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Attempts of the given kind that started on the given process and have not finished.</summary>
    public async Task<int> CountRunningAsync(string kind, int pid)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM attempt WHERE kind = $k AND pid = $p AND finished_at IS NULL";
        command.Parameters.AddWithValue("$k", kind);
        command.Parameters.AddWithValue("$p", pid);

        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<HandlerAttempt>> ReadAttemptsAsync() => await ReadAsync(null);

    /// <summary>The attempts that ran on one process.</summary>
    public async Task<IReadOnlyList<HandlerAttempt>> ReadAttemptsAsync(int pid) => await ReadAsync(pid);

    private static string Stamp(DateTime utc) => utc.ToString("O", CultureInfo.InvariantCulture);

    private static DateTime Parse(string text) =>
        DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private async Task<IReadOnlyList<HandlerAttempt>> ReadAsync(int? pid)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT job_id, attempt_id, pid, started_at, finished_at FROM attempt";
        if (pid is { } only)
        {
            command.CommandText += " WHERE pid = $p";
            command.Parameters.AddWithValue("$p", only);
        }

        await using var reader = await command.ExecuteReaderAsync();
        var attempts = new List<HandlerAttempt>();
        while (await reader.ReadAsync())
        {
            attempts.Add(new HandlerAttempt(
                Guid.Parse(reader.GetString(0)),
                Guid.Parse(reader.GetString(1)),
                reader.GetInt32(2),
                Parse(reader.GetString(3)),
                await reader.IsDBNullAsync(4) ? null : Parse(reader.GetString(4))));
        }

        return attempts;
    }

    // Without SQLite's own busy handler the client library meets a write lock held by another process by sleeping
    // 150 ms and trying again, so an attempt's finish, stamped when the handler returned, could become visible well
    // after a read that should have seen it. SQLite's handler waits in steps of a few milliseconds instead.
    private const string BusyTimeout = "PRAGMA busy_timeout = 30000;";

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = BusyTimeout;
        command.ExecuteNonQuery();

        return connection;
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = BusyTimeout;
        await command.ExecuteNonQueryAsync();

        return connection;
    }
}
