using Microsoft.Extensions.Logging;
using Warp.Core;

namespace Warp.Provider.Sqlite;

internal sealed class SqliteLockProvider : IWarpLockProvider
{
    private readonly SqliteLockSource _source;
    private readonly ILogger _logger;

    public SqliteLockProvider(SqliteLockSource source, ILogger<SqliteLockProvider> logger)
    {
        _source = source;
        _logger = logger;
    }

    public async Task<IAsyncDisposable?> TryAcquireAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        // Releasing must never throw — see SafeReleaseLockHandle.
        return SafeReleaseLockHandle.Wrap(await _source.TryAcquireAsync(name, timeout, ct), name, _logger);
    }
}
