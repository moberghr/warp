using System.Collections.Concurrent;
using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>
/// Per-process cache for topology reads (§8.35): a result is reused for <see cref="Ttl"/>, and concurrent identical
/// requests share one in-flight read. A plain singleton rather than <c>IMemoryCache</c>, so an <c>AddWarp</c>-only
/// process needs nothing else registered. A waiter never inherits another request's failure or cancellation: if
/// the shared read does not complete, the entry is dropped and the waiter reads for itself.
/// </summary>
internal sealed class TopologyCache
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    public const int MaxEntries = 32;

    private readonly ConcurrentDictionary<TopologyCacheKey, Entry> _entries = new();
    private readonly TimeProvider _timeProvider;

    public TopologyCache(TimeProvider timeProvider) => _timeProvider = timeProvider;

    public int Count => _entries.Count;

    public async Task<TopologyModel> GetOrCreate(TopologyCacheKey key, Func<CancellationToken, Task<TopologyModel>> read, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();

        if (_entries.TryGetValue(key, out var existing) && (!existing.Task.IsCompleted || now - existing.CreatedAt < Ttl))
        {
            try
            {
                return await existing.Task.WaitAsync(ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                _entries.TryRemove(new KeyValuePair<TopologyCacheKey, Entry>(key, existing));
            }
        }

        var entry = new Entry(read(ct), now);
        _entries[key] = entry;
        Trim(now);

        try
        {
            return await entry.Task;
        }
        catch
        {
            _entries.TryRemove(new KeyValuePair<TopologyCacheKey, Entry>(key, entry));
            throw;
        }
    }

    private void Trim(DateTimeOffset now)
    {
        if (_entries.Count <= MaxEntries)
        {
            return;
        }

        foreach (var stale in _entries.Where(x => x.Value.Task.IsCompleted && now - x.Value.CreatedAt >= Ttl).ToList())
        {
            _entries.TryRemove(stale);
        }

        foreach (var oldest in _entries.OrderBy(x => x.Value.CreatedAt).Take(Math.Max(0, _entries.Count - MaxEntries)).ToList())
        {
            _entries.TryRemove(oldest);
        }
    }

    private sealed record Entry(Task<TopologyModel> Task, DateTimeOffset CreatedAt);
}

internal readonly record struct TopologyCacheKey(DateTime From, DateTime To);
