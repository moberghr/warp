using Microsoft.Data.Sqlite;

namespace Warp.Provider.Sqlite;

// Which file a connection string opens, as Microsoft.Data.Sqlite resolves it. Null for a database that no other
// connection can share: in memory (":memory:", Mode=Memory, a "file:" URI with mode=memory) or the empty data
// source, which SQLite opens as a temporary database private to the connection.
internal static class SqliteDatabaseFile
{
    public const string LockDirectorySuffix = ".warp-locks";

    private const string DataDirectoryMacro = "|DataDirectory|";
    private const string UriPrefix = "file:";
    private const string MemoryName = ":memory:";

    public static string? Resolve(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (builder.Mode == SqliteOpenMode.Memory)
        {
            return null;
        }

        var source = builder.DataSource;
        if (string.IsNullOrEmpty(source) || string.Equals(source, MemoryName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (source.StartsWith(UriPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return ResolveUri(source);
        }

        // Expanded as Microsoft.Data.Sqlite expands it when it opens the file.
        if (source.StartsWith(DataDirectoryMacro, StringComparison.OrdinalIgnoreCase))
        {
            var dataDirectory = AppDomain.CurrentDomain.GetData("DataDirectory") as string;
            if (string.IsNullOrEmpty(dataDirectory))
            {
                dataDirectory = AppDomain.CurrentDomain.BaseDirectory;
            }

            source = Path.Combine(dataDirectory, source[DataDirectoryMacro.Length..]);
        }

        // A relative path is opened against the working directory, which is what GetFullPath resolves against.
        return Path.GetFullPath(source);
    }

    // A database only its own connection sees: in memory without a shared cache (":memory:", Mode=Memory, a "file:"
    // URI with mode=memory), or the empty data source. A second connection with the same string opens a new, empty one.
    public static bool IsPrivateToItsConnection(string? connectionString)
    {
        if (Resolve(connectionString) is not null)
        {
            return false;
        }

        var builder = new SqliteConnectionStringBuilder(connectionString ?? string.Empty);
        var source = builder.DataSource;
        if (string.IsNullOrEmpty(source))
        {
            return true;
        }

        var queryStart = source.IndexOf('?', StringComparison.Ordinal);
        var sharedInUri = source.StartsWith(UriPrefix, StringComparison.OrdinalIgnoreCase)
            && queryStart >= 0
            && source[(queryStart + 1)..].Split('&').Any(x => string.Equals(x, "cache=shared", StringComparison.OrdinalIgnoreCase));

        return builder.Cache != SqliteCacheMode.Shared && !sharedInUri;
    }

    // Opened read-only: Mode=ReadOnly, or a "file:" URI with mode=ro. Warp's own contexts open with the same string, so
    // a server on it would fail at its first write.
    public static bool IsReadOnly(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (builder.Mode == SqliteOpenMode.ReadOnly)
        {
            return true;
        }

        var source = builder.DataSource;
        var queryStart = source.IndexOf('?', StringComparison.Ordinal);

        return source.StartsWith(UriPrefix, StringComparison.OrdinalIgnoreCase)
            && queryStart >= 0
            && source[(queryStart + 1)..].Split('&').Any(x => string.Equals(x, "mode=ro", StringComparison.OrdinalIgnoreCase));
    }

    // A Windows UNC path (\\server\share\..., or \\?\UNC\...): a network share. A local device path (\\?\C:\, \\.\) is
    // not one. Mounted network file systems are not detected (they look like local paths).
    public static bool IsUncPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal)
            && !path.StartsWith(@"\\?\", StringComparison.Ordinal)
            && !path.StartsWith(@"\\.\", StringComparison.Ordinal);
    }

    private static string? ResolveUri(string source)
    {
        var queryStart = source.IndexOf('?', StringComparison.Ordinal);
        var path = queryStart < 0 ? source[UriPrefix.Length..] : source[UriPrefix.Length..queryStart];
        var query = queryStart < 0 ? string.Empty : source[(queryStart + 1)..];
        if (query.Contains("mode=memory", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(path)
            || string.Equals(path, MemoryName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var local = path.StartsWith("//", StringComparison.Ordinal)
            ? new Uri(UriPrefix + path).LocalPath
            : Uri.UnescapeDataString(path);

        return Path.GetFullPath(local);
    }
}
