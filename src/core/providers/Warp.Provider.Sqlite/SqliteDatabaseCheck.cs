using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Warp.Provider.Sqlite;

// What a Warp process needs from its SQLite database before it starts. Each refusal names the setting to change.
internal static class SqliteDatabaseCheck
{
    // UPDATE ... RETURNING (the claims, the completion, the keep-alive, the scheduled activation, the heartbeat).
    // UPDATE ... FROM (3.33), INSERT ... ON CONFLICT (3.24) and json_each are older than it.
    public static readonly Version RequiredVersion = new(3, 35, 0);

    // SQLite result codes (https://sqlite.org/rescode.html), primary codes in the low byte.
    private const int Busy = 5;
    private const int Locked = 6;
    private const int Corrupt = 11;
    private const int CannotOpen = 14;
    private const int NotADatabase = 26;

    public static InvalidOperationException InMemoryServer()
    {
        return new InvalidOperationException(
            "A Warp server on SQLite needs a FILE database: an in-memory database is private to one connection, and Warp's " +
            "workers and server tasks open their own. Point the connection string at a file (\"Data Source=app.db\"). " +
            "An application that only publishes (AddWarp) may use an in-memory database that Warp's context can share: one open " +
            "connection (UseSqlite(connection)) or a named shared-cache database.");
    }

    public static InvalidOperationException ReadOnlyServer(string file)
    {
        return new InvalidOperationException(
            $"A Warp server on SQLite needs to write to '{file}', but the connection string opens it read-only (Mode=ReadOnly " +
            "or mode=ro). Warp's workers and server tasks open their own connections with the same string. Remove the " +
            "read-only mode, or register only AddWarp (no server) in a process that must not write.");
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
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT sqlite_version();";
            EnsureVersion(Convert.ToString(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? string.Empty);

            // The first statement that reads the file: a file that is not a database, or a damaged one, fails here.
            command.CommandText = "PRAGMA journal_mode;";
            EnsureJournalMode(Convert.ToString(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? string.Empty, file);
        }
        catch (SqliteException e) when ((e.SqliteErrorCode & 0xFF) == CannotOpen)
        {
            throw CannotOpenFile(file, e);
        }
        catch (SqliteException e) when ((e.SqliteErrorCode & 0xFF) is NotADatabase or Corrupt)
        {
            throw new InvalidOperationException(
                $"'{file}' is not a SQLite database, or it is damaged (SQLite error {e.SqliteErrorCode}). Point the connection " +
                "string at the application's database file, or restore it from a backup.",
                e);
        }
        catch (SqliteException e) when ((e.SqliteErrorCode & 0xFF) is not (Busy or Locked))
        {
            // Which error a file this process cannot use raises depends on the platform: Windows answers a directory
            // that refuses new files with CANTOPEN, Linux does not. A busy database is left as it is (it is transient).
            throw CannotOpenFile(file, e);
        }
    }

    // CANTOPEN also comes from a statement on a file that opened: in WAL mode the first read creates the -shm file (and a
    // write the -wal file) beside the database, so a directory this process may not create files in fails there. Only a
    // file that does not exist is a database to create.
    private static InvalidOperationException CannotOpenFile(string file, SqliteException e)
    {
        if (!System.IO.File.Exists(file))
        {
            return new InvalidOperationException(
                $"Warp cannot open the SQLite database '{file}'. It must exist before Warp starts: apply the migrations " +
                "(or EnsureCreated) first.",
                e);
        }

        return new InvalidOperationException(
            $"Warp could not open the SQLite database '{file}' (SQLite error {e.SqliteErrorCode}: {e.Message}). The file exists: check that " +
            "this process may read and write the file AND create files in its directory (in WAL mode SQLite keeps the " +
            "'-wal' and '-shm' files beside the database).",
            e);
    }
}
