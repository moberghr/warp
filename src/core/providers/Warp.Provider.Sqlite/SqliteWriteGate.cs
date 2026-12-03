using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace Warp.Provider.Sqlite;

// One asynchronous queue for the writers of a database file inside this process.
//
// SQLite has one writer, and Microsoft.Data.Sqlite waits for a busy database by sleeping the calling thread in a retry
// loop for the whole command timeout. Under load, every worker, flush and server task waiting on the write lock that
// way holds a thread-pool thread, and the pool starves (measured: pending work items peaking at 118 and 196 without the
// gate, against 51 with it). Warp's own contexts therefore take this gate first, asynchronously, before a write
// transaction begins or an auto-commit write runs, so writers in this process queue without a thread; only the one
// that holds the gate goes on to SQLite's lock.
//
// One gate per database file per process (two Warp hosts in one process on one file share it), held by one connection
// at a time. A connection that holds it does not take it again. A wait that outlasts the command timeout fails as a busy
// database does (SqliteException, SQLITE_BUSY), so the exception classifier and the callers' retries treat both alike.
// The application's own context takes it too (IWarpApplicationContextInterceptors), so a handler's write queues the same
// way. Only another process, or a raw connection, still meets Warp's writers at SQLite's lock.
//
// CA1001: a gate lives for the whole process, one per database file in a static map; nothing ever disposes it.
#pragma warning disable CA1001
internal sealed class SqliteWriteGate
#pragma warning restore CA1001
{
    private const int Busy = 5;

    private static readonly ConcurrentDictionary<string, SqliteWriteGate> GatesByFile =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, SqliteWriteGate?> GatesByConnectionString = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _heldKeys = new(StringComparer.Ordinal);
    private object? _holder;
    private long _heldSince;

    private SqliteWriteGate(string file) => File = file;

    // The database file this gate queues writers for.
    public string File { get; }

    // The connection that holds the gate, if any.
    public object? Holder => Volatile.Read(ref _holder);

    // The gate of a file (its full path), shared by every connection to it in this process.
    public static SqliteWriteGate ForFile(string file) => GatesByFile.GetOrAdd(file, static x => new SqliteWriteGate(x));

    // The gate of the file a connection string opens, or null for a database with no file (private to its connection).
    public static SqliteWriteGate? For(string? connectionString)
    {
        if (string.IsNullOrEmpty(connectionString))
        {
            return null;
        }

        return GatesByConnectionString.GetOrAdd(
            connectionString,
            static x => SqliteDatabaseFile.Resolve(x) is { } file ? ForFile(file) : null);
    }

    // A connection's command timeout in seconds as SQLite reads it (zero: no limit, as Microsoft.Data.Sqlite).
    public static TimeSpan Timeout(int seconds) => seconds <= 0 ? System.Threading.Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(seconds);

    public bool IsHeldBy(object connection) => ReferenceEquals(Volatile.Read(ref _holder), connection);

    // Takes the gate for the connection, waiting asynchronously up to the timeout. False when the connection already held
    // it (nothing to release for this call). A wait that runs out throws as a busy database.
    public async ValueTask<bool> AcquireAsync(object connection, TimeSpan timeout, CancellationToken ct)
    {
        if (IsHeldBy(connection))
        {
            return false;
        }

        if (!await _semaphore.WaitAsync(timeout, ct).ConfigureAwait(false))
        {
            throw TimedOut(timeout);
        }

        Hold(connection);

        return true;
    }

    // The synchronous form, for EF's synchronous paths (which block anyway).
    public bool Acquire(object connection, TimeSpan timeout)
    {
        if (IsHeldBy(connection))
        {
            return false;
        }

        if (!_semaphore.Wait(timeout))
        {
            throw TimedOut(timeout);
        }

        Hold(connection);

        return true;
    }

    // Marks a key held by a RunUnderTransactionLockAsync caller in this process; false when one already holds it. The keyed
    // half of that try-lock: the write lock itself covers every key, so only the key decides whether the lock is "held by
    // another caller".
    public bool TryHoldKey(string key) => _heldKeys.TryAdd(key, 0);

    public void ReleaseKey(string key) => _heldKeys.TryRemove(key, out _);

    // Releases the gate if the connection holds it; any other call is a no-op, so every end path may call it.
    public void Release(object connection)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _holder, null, connection), connection))
        {
            _semaphore.Release();
        }
    }

    private void Hold(object connection)
    {
        Volatile.Write(ref _heldSince, Stopwatch.GetTimestamp());
        Volatile.Write(ref _holder, connection);
    }

    // Says how long the current holder has had the gate: a holder pinned for most of the timeout is the one to look at.
    private SqliteException TimedOut(TimeSpan timeout)
    {
        var heldFor = Holder is null ? "the gate was just released" : $"the current holder has held it for {Stopwatch.GetElapsedTime(Volatile.Read(ref _heldSince)).TotalSeconds:0.0} s";

        return new SqliteException(
            $"SQLite Error 5: 'database is locked'. Warp's write gate for '{File}' stayed taken by other writers in this process for the whole {timeout.TotalSeconds:0.#} s command timeout; {heldFor}.",
            Busy,
            Busy);
    }
}
