namespace Warp.Provider.Sqlite;

/// <summary>
/// Options for <c>opt.UseSqlite(x => ...)</c>.
/// </summary>
public sealed class WarpSqliteOptions
{
    /// <summary>
    /// The directory that holds Warp's lock files (<c>[Mutex]</c>, <c>[Semaphore]</c>, <c>[RateLimit]</c>, sagas,
    /// recurring-job registration). Every Warp process that shares the database must use the same directory, on
    /// the same host. Default <see langword="null"/>: the database file's full path with <c>.warp-locks</c>
    /// appended (<c>/data/app.db</c> locks in <c>/data/app.db.warp-locks/</c>), which every process derives from
    /// the same connection string. A database with no file (in memory) is private to one process, and its locks
    /// are then taken in the process.
    /// </summary>
    public string? LockDirectory { get; set; }
}
