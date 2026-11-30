using System.Collections.Concurrent;
using Warp.Core.Models;

namespace Warp.Core.Services;

// Per-process cache for topology reads (§8.35): a result is reused for Ttl, and concurrent identical
// requests share one in-flight read. A plain singleton rather than `IMemoryCache`, so an `AddWarp`-only
// process needs nothing else registered. A waiter never inherits another request's failure or cancellation: if
// the shared read does not complete, the entry is dropped and the waiter reads for itself.
internal sealed class TopologyCache
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    public const int MaxEntries = 32;

    private readonly ConcurrentDictionary<TopologyCacheKey, Entry> _entries = new();
    private readonly TimeProvider _timeProvider;

    public TopologyCache(TimeProvider timeProvider) => _timeProvider = timeProvider;

    public int Count => _entries.Count;

    // AddOrUpdate decides atomically which entry a key holds, and the entry's read is a Lazy that only the winner's
    // first await starts: two requests that miss at the same moment share one read instead of racing two.
    public async Task<TopologyModel> GetOrCreate(TopologyCacheKey key, Func<CancellationToken, Task<TopologyModel>> read, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        var candidate = new Entry(new Lazy<Task<TopologyModel>>(() => read(ct), LazyThreadSafetyMode.ExecutionAndPublication), now);
        var entry = _entries.AddOrUpdate(key, candidate, (_, current) => IsUsable(current, now) ? current : candidate);
        var owner = ReferenceEquals(entry, candidate);
        if (owner)
        {
            Trim(now);
        }

        try
        {
            return owner ? await entry.Read.Value : await entry.Read.Value.WaitAsync(ct);
        }
        catch (Exception) when (!owner && !ct.IsCancellationRequested)
        {
            // The shared read failed or its request was cancelled: never inherit that, read again for this request.
            _entries.TryRemove(new KeyValuePair<TopologyCacheKey, Entry>(key, entry));

            return await GetOrCreate(key, read, ct);
        }
        catch
        {
            _entries.TryRemove(new KeyValuePair<TopologyCacheKey, Entry>(key, entry));
            throw;
        }
    }

    // A read still running is always shared; a finished one only while fresh and successful.
    private static bool IsUsable(Entry entry, DateTimeOffset now)
    {
        if (!entry.Read.IsValueCreated || !entry.Read.Value.IsCompleted)
        {
            return true;
        }

        return entry.Read.Value.IsCompletedSuccessfully && now - entry.CreatedAt < Ttl;
    }

    private void Trim(DateTimeOffset now)
    {
        if (_entries.Count <= MaxEntries)
        {
            return;
        }

        foreach (var stale in _entries.Where(x => !IsUsable(x.Value, now)).ToList())
        {
            _entries.TryRemove(stale);
        }

        foreach (var oldest in _entries.OrderBy(x => x.Value.CreatedAt).Take(Math.Max(0, _entries.Count - MaxEntries)).ToList())
        {
            _entries.TryRemove(oldest);
        }
    }

    private sealed record Entry(Lazy<Task<TopologyModel>> Read, DateTimeOffset CreatedAt);
}

internal readonly record struct TopologyCacheKey(DateTime From, DateTime To);
