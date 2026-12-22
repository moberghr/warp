using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Warp.FaultSuite.Effects;

/// <summary>One run of the singleton probe service: where it ran, when it started, its last sign of life, and when it stopped.</summary>
public sealed record SingletonRun(Guid RunId, int ProcessId, DateTime StartedAt, DateTime LastBeat, DateTime? EndedAt);

/// <summary>
/// The singleton probe's own record, a table of its own in the trial's effect store file, written by the service in
/// every worker process: a row when a run starts, a beat while it runs, an end when it stops. A run on a killed process
/// has no end; its last beat says when it last ran.
/// </summary>
public sealed class SingletonRuns
{
    private readonly string _connectionString;

    public SingletonRuns(string path)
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
        await ExecuteAsync(
            """
            CREATE TABLE IF NOT EXISTS singleton_run (
                run_id TEXT PRIMARY KEY,
                pid INTEGER NOT NULL,
                started_at TEXT NOT NULL,
                last_beat TEXT NOT NULL,
                ended_at TEXT NULL);
            """,
            _ => { });
    }

    public Task StartedAsync(Guid runId) =>
        ExecuteAsync("INSERT INTO singleton_run (run_id, pid, started_at, last_beat) VALUES ($r, $p, $t, $t)", x =>
        {
            x.AddWithValue("$r", runId.ToString());
            x.AddWithValue("$p", Environment.ProcessId);
            x.AddWithValue("$t", Now());
        });

    public Task BeatAsync(Guid runId) =>
        ExecuteAsync("UPDATE singleton_run SET last_beat = $t WHERE run_id = $r", x =>
        {
            x.AddWithValue("$r", runId.ToString());
            x.AddWithValue("$t", Now());
        });

    public Task EndedAsync(Guid runId) =>
        ExecuteAsync("UPDATE singleton_run SET last_beat = $t, ended_at = $t WHERE run_id = $r", x =>
        {
            x.AddWithValue("$r", runId.ToString());
            x.AddWithValue("$t", Now());
        });

    public async Task<IReadOnlyList<SingletonRun>> ReadAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT run_id, pid, started_at, last_beat, ended_at FROM singleton_run ORDER BY started_at";
        await using var reader = await command.ExecuteReaderAsync();
        var runs = new List<SingletonRun>();
        while (await reader.ReadAsync())
        {
            runs.Add(new SingletonRun(
                Guid.Parse(reader.GetString(0)),
                reader.GetInt32(1),
                Parse(reader.GetString(2)),
                Parse(reader.GetString(3)),
                await reader.IsDBNullAsync(4) ? null : Parse(reader.GetString(4))));
        }

        return runs;
    }

    private static string Now() => DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    private static DateTime Parse(string text) =>
        DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private async Task ExecuteAsync(string sql, Action<SqliteParameterCollection> parameters)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        parameters(command.Parameters);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();

        return connection;
    }
}
