using System.Security.Cryptography;
using System.Text;
using Medallion.Threading.FileSystem;
using Warp.Core;

namespace Warp.Provider.Sqlite;

// Where the SQLite provider's session-scoped locks live (rule 2.16). A file database: one lock file per name in a
// directory beside it, which excludes across every process on the host and is released by the operating system
// when its process dies. A database with no file (in memory) is private to its process, so the locks are taken in
// the process. Both providers of a process share one source.
internal sealed class SqliteLockSource : IDisposable
{
    private readonly FileDistributedSynchronizationProvider? _files;
    private readonly InProcessLockProvider? _inProcess;

    public SqliteLockSource(string? directory)
    {
        Directory = directory;
        if (directory is null)
        {
            _inProcess = new InProcessLockProvider();

            return;
        }

        _files = new FileDistributedSynchronizationProvider(new DirectoryInfo(directory));
    }

    public string? Directory { get; }

    // A lock or semaphore name can carry a tenant identifier (rule 1.2) and need not be a valid file name, so the
    // file is named after its SHA-256 instead.
    public static string FileName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
    }

    // Unwrapped: the providers wrap what they return in SafeReleaseLockHandle.
    public async Task<IAsyncDisposable?> TryAcquireAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        if (_files is null)
        {
            return await _inProcess!.TryAcquireAsync(name, timeout, ct);
        }

        return await _files.CreateLock(FileName(name)).TryAcquireAsync(timeout, ct);
    }

    public void Dispose() => _inProcess?.Dispose();
}
