using Microsoft.EntityFrameworkCore;
using Warp.Core.BackgroundServices;
using Warp.Core.Data.Entities;
using Warp.Core.Models;

namespace Warp.Core.Bridging;

/// <summary>
/// The dashboard's Listeners page (#441). Registered only by <c>AddBridgeListener</c>, so its presence is the
/// page's nav flag and the routes answer 404 in a process without listeners.
/// </summary>
public interface IBridgeListenerQueryService
{
    /// <summary>One row per listener registered in this process, with its state and counts from the database.</summary>
    Task<IReadOnlyList<BridgeListenerModel>> ListAsync(CancellationToken ct);
}

// Rows come from this process's registrations (kind, address, queue are not stored anywhere); state, last
// receive and counts come from the database, so they cover every server running the listener.
internal sealed class BridgeListenerQueryService : IBridgeListenerQueryService
{
    private readonly DbContext _context;
    private readonly IReadOnlyList<BridgeListenerRegistration> _listeners;
    private readonly TimeProvider _time;

    public BridgeListenerQueryService(DbContext context, IEnumerable<BridgeListenerRegistration> listeners, TimeProvider time)
    {
        _context = context;
        _listeners = [.. listeners];
        _time = time;
    }

    public async Task<IReadOnlyList<BridgeListenerModel>> ListAsync(CancellationToken ct)
    {
        var names = _listeners.Select(x => x.Name).ToList();

        var instances = await _context.Set<BackgroundServiceInstance>()
            .AsNoTracking()
            .Where(x => names.Contains(x.ServiceName))
            .Select(x => new { x.ServiceName, x.Status })
            .ToListAsync(ct);

        var folded = await _context.Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith(BridgeListenerStats.CounterPrefix) || x.Key.StartsWith(BridgeListenerStats.GaugePrefix))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(ct);

        var pending = await _context.Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith(BridgeListenerStats.CounterPrefix))
            .GroupBy(x => x.Key)
            .Select(x => new { x.Key, Value = x.Sum(y => (long)y.Value) })
            .ToListAsync(ct);

        var values = folded.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        foreach (var counter in pending)
        {
            values[counter.Key] = values.GetValueOrDefault(counter.Key) + counter.Value;
        }

        var now = _time.GetUtcNow().UtcDateTime;

        return [.. _listeners.Select(x =>
        {
            var statuses = instances
                .Where(y => string.Equals(y.ServiceName, x.Name, StringComparison.Ordinal))
                .Select(y => y.Status)
                .ToList();
            var lastReceive = BridgeListenerStats.ToTime(Gauge(values, BridgeListenerStats.LastReceive(x.Name)));
            var lastError = BridgeListenerStats.ToTime(Gauge(values, BridgeListenerStats.LastError(x.Name)));

            return new BridgeListenerModel
            {
                Name = x.Name,
                Kind = x.Kind,
                Address = x.Address,
                Queue = x.Queue,
                State = StateOf(statuses, lastReceive, lastError, now),
                Instances = statuses.Count(y => y == BackgroundServiceStatus.Running),
                LastReceiveAt = lastReceive,
                LastErrorAt = lastError,
                Received = values.GetValueOrDefault(BridgeListenerStats.Received(x.Name)),
                Duplicates = values.GetValueOrDefault(BridgeListenerStats.Duplicates(x.Name)),
                Unmapped = values.GetValueOrDefault(BridgeListenerStats.Unmapped(x.Name)),
            };
        }),];
    }

    internal static string StateOf(IReadOnlyCollection<BackgroundServiceStatus> statuses, DateTime? lastReceive, DateTime? lastError, DateTime now)
    {
        if (statuses.Count == 0)
        {
            return BridgeListenerStates.Stopped;
        }

        if (statuses.Any(x => x is BackgroundServiceStatus.Faulted or BackgroundServiceStatus.Restarting or BackgroundServiceStatus.ConfigurationMismatch))
        {
            return BridgeListenerStates.Failing;
        }

        var failedSinceLastReceive = lastError is { } error
            && (lastReceive is null || error > lastReceive)
            && now - error < BridgeListenerStates.FailingWindow;

        return failedSinceLastReceive ? BridgeListenerStates.Failing : BridgeListenerStates.Running;
    }

    private static long? Gauge(Dictionary<string, long> values, string key) =>
        values.TryGetValue(key, out var value) ? value : null;
}
