using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Warp.Core;

namespace Warp.Provider.Sqlite;

// A file lock is exclusive-only, so a semaphore of N is N slot locks named {name}:0..{name}:{N-1}, tried in turn
// from a random start, the first free one taken: the scheme PostgresSemaphoreProvider uses, with the same try order,
// the same zero-timeout tries per slot and the same in-process cache that lets sibling workers skip a slot this
// process already holds without touching the file.
internal sealed class SqliteSemaphoreProvider : IWarpSemaphoreProvider
{
    private readonly SqliteLockSource _source;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<(string Name, int Slot), byte> _heldInProcess = new();

    public SqliteSemaphoreProvider(SqliteLockSource source, ILogger<SqliteSemaphoreProvider> logger)
    {
        _source = source;
        _logger = logger;
    }

    public async Task<IAsyncDisposable?> TryAcquireAsync(string name, int maxCount, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);

        if (maxCount == 1)
        {
            // Releasing must never throw — see SafeReleaseLockHandle.
            return SafeReleaseLockHandle.Wrap(await _source.TryAcquireAsync(name, timeout, ct), name, _logger);
        }

        var start = Random.Shared.Next(maxCount);
        for (var k = 0; k < maxCount; k++)
        {
            var i = (start + k) % maxCount;

            if (_heldInProcess.ContainsKey((name, i)))
            {
                continue;
            }

            var handle = await _source.TryAcquireAsync($"{name}:{i}", TimeSpan.Zero, ct);
            if (handle == null)
            {
                continue;
            }

            _heldInProcess.TryAdd((name, i), 0);

            // Wrapped OUTSIDE SlotHandle so a failing release still frees the in-process slot
            // (SlotHandle's finally) and then gets swallowed rather than surfacing to the caller.
            return SafeReleaseLockHandle.Wrap(
                new SlotHandle(handle, () => _heldInProcess.TryRemove((name, i), out _)),
                name,
                _logger);
        }

        return null;
    }

    private sealed class SlotHandle : IAsyncDisposable
    {
        private readonly IAsyncDisposable _inner;
        private readonly Action _onDispose;

        public SlotHandle(IAsyncDisposable inner, Action onDispose)
        {
            _inner = inner;
            _onDispose = onDispose;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _inner.DisposeAsync();
            }
            finally
            {
                _onDispose();
            }
        }
    }
}
