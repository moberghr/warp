using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Warp.Provider.Sqlite;

// What a Warp process needs from its SQLite database before it starts. Each refusal names the setting to change.
internal static class SqliteDatabaseCheck
{
    // UPDATE ... RETURNING (the claims, the completion, the keep-alive, the scheduled activation, the heartbeat).
    // UPDATE ... FROM (3.33), INSERT ... ON CONFLICT (3.24) and json_each are older than it.
    public static readonly Version RequiredVersion = new(3, 35, 0);

    public static InvalidOperationException InMemoryServer()
    {
        return new InvalidOperationException(
            "A Warp server on SQLite needs a FILE database: an in-memory database is private to one connection, and Warp's " +
            "workers and server tasks open their own. Point the connection string at a file (\"Data Source=app.db\"). " +
            "An application that only publishes (AddWarp) may use an in-memory database; Warp's services then use its context.");
    }

    public static void EnsureSchema(string? schema)
    {
        if (schema is null)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Warp on SQLite needs Schema = null, and it is '{schema}'. SQLite has no schemas. " +
            "Set opt.Schema = null in AddWarp / AddWarpServer.");
    }

    public static void EnsureVersion(string reported)
    {
        if (Version.TryParse(reported, out var version) && version >= RequiredVersion)
        {
            return;
        }

        throw new InvalidOperationException(
            string.Create(CultureInfo.InvariantCulture, $"Warp needs SQLite {RequiredVersion} or newer (UPDATE ... RETURNING); the library in this process reports '{reported}'. ") +
            "Remove any SQLitePCLRaw bundle or native SQLite that replaces the one Microsoft.EntityFrameworkCore.Sqlite brings, or update it.");
    }

    public static void EnsureJournalMode(string mode, string file)
    {
        if (string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Warp on SQLite needs the database in WAL mode (readers must not block the one writer); '{file}' is in '{mode}' mode. " +
            "Run 'PRAGMA journal_mode=WAL;' on it once (the mode is stored in the file). EF Core's EnsureCreated and Migrate " +
            "set it when they create the database, so this is a database created some other way.");
    }

    // Opened READ-WRITE, never create: a check that created an empty file would leave it in the default journal mode,
    // and a later Migrate on the existing file would not switch it to WAL. Not pooled: a one-off connection, whose
    // different string would otherwise leave a pool of its own holding the file open.
    public static async Task EnsureAsync(string connectionString, string file, CancellationToken ct)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString)
        {
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        };

        await using var connection = new SqliteConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
        }
        catch (SqliteException e)
        {
            throw new InvalidOperationException(
                $"Warp cannot open the SQLite database '{file}'. It must exist before Warp starts: apply the migrations " +
                "(or EnsureCreated) first.",
                e);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version();";
        EnsureVersion(Convert.ToString(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? string.Empty);

        command.CommandText = "PRAGMA journal_mode;";
        EnsureJournalMode(Convert.ToString(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? string.Empty, file);
    }
}
