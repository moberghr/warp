using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Warp.Provider.Sqlite;

/// <summary>
/// One asynchronous queue for the writers of a database file inside this process.
/// <para>
/// SQLite has one writer, and Microsoft.Data.Sqlite waits for a busy database by sleeping the calling thread in a
/// retry loop for the whole command timeout. Under load, every worker, flush and server task of the process waiting
/// on the write lock that way holds a thread-pool thread, and the pool starves. Warp's own contexts therefore take
/// this gate first, asynchronously, before a write transaction begins or an auto-commit write runs, so writers in
/// this process queue without a thread; only the one that holds the gate goes on to SQLite's lock.
/// </para>
/// <para>
/// One gate per database file per process (two Warp hosts in one process on one file share it), held by one
/// connection at a time. A connection that holds it does not take it again. A wait that outlasts the command timeout
/// fails as a busy database does (<see cref="SqliteException"/>, SQLITE_BUSY), so the exception classifier and the
/// callers' retries treat both alike. The application's own context is not gated: its writes still meet Warp's at
/// SQLite's lock, as a writer in another process does.
/// </para>
/// </summary>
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

    private SqliteWriteGate(string file) => File = file;

    /// <summary>The database file this gate queues writers for.</summary>
    public string File { get; }

    /// <summary>The connection that holds the gate, if any.</summary>
    public object? Holder => Volatile.Read(ref _holder);

    /// <summary>The gate of <paramref name="file"/> (a full path), shared by every connection to it in this process.</summary>
    public static SqliteWriteGate ForFile(string file) => GatesByFile.GetOrAdd(file, static x => new SqliteWriteGate(x));

    /// <summary>The gate of the file <paramref name="connectionString"/> opens, or null for a database with no file (private to its connection).</summary>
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

    public bool IsHeldBy(object connection) => ReferenceEquals(Volatile.Read(ref _holder), connection);

    /// <summary>
    /// Takes the gate for <paramref name="connection"/>, waiting asynchronously up to <paramref name="timeout"/>.
    /// Returns false when the connection already held it (nothing to release for this call).
    /// </summary>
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

        Volatile.Write(ref _holder, connection);

        return true;
    }

    /// <summary>The synchronous form of <see cref="AcquireAsync"/>, for EF's synchronous paths (which block anyway).</summary>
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

        Volatile.Write(ref _holder, connection);

        return true;
    }

    /// <summary>Takes the gate only if it is free right now (the try-lock of <c>RunUnderTransactionLockAsync</c>).</summary>
    public bool TryAcquire(object connection)
    {
        if (IsHeldBy(connection))
        {
            return true;
        }

        if (!_semaphore.Wait(TimeSpan.Zero))
        {
            return false;
        }

        Volatile.Write(ref _holder, connection);

        return true;
    }

    /// <summary>
    /// Marks <paramref name="key"/> held by a <c>RunUnderTransactionLockAsync</c> caller in this process; false when
    /// one already holds it. The keyed half of that try-lock: the write lock itself covers every key, so only the key
    /// decides whether the lock is "held by another caller".
    /// </summary>
    public bool TryHoldKey(string key) => _heldKeys.TryAdd(key, 0);

    public void ReleaseKey(string key) => _heldKeys.TryRemove(key, out _);

    /// <summary>Releases the gate if <paramref name="connection"/> holds it; any other call is a no-op, so every end path may call it.</summary>
    public void Release(object connection)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _holder, null, connection), connection))
        {
            _semaphore.Release();
        }
    }

    // A connection's command timeout in seconds as SQLite reads it (zero: no limit, as Microsoft.Data.Sqlite).
    public static TimeSpan Timeout(int seconds) => seconds <= 0 ? System.Threading.Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(seconds);

    private SqliteException TimedOut(TimeSpan timeout) =>
        new($"SQLite Error 5: 'database is locked'. Another writer in this process held '{File}' for the whole {timeout.TotalSeconds:0.#} s command timeout (Warp's write gate).", Busy, Busy);
}
