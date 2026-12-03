using Microsoft.EntityFrameworkCore;
using Warp.Core.BackgroundServices;
using Warp.Core.Data.Entities;
using Warp.Core.Models;

namespace Warp.Core.Bridging;

/// <summary>
/// The dashboard's Listeners page (#441). Registered by <c>AddWarp</c>, so a dashboard-only process lists the
/// listeners its servers run; the nav shows the page and the routes answer only when <see cref="HasListenersAsync"/>.
/// </summary>
public interface IBridgeListenerQueryService
{
    /// <summary>Whether any listener is registered in this process or was run by a server within <see cref="BridgeListenerStates.ForgetAfter"/>.</summary>
    Task<bool> HasListenersAsync(CancellationToken ct);

    /// <summary>One row per listener, with its state and counts from the database.</summary>
    Task<IReadOnlyList<BridgeListenerModel>> ListAsync(CancellationToken ct);
}

// Rows: this process's registrations, plus the identity rows every running listener writes (so a dashboard-only
// process sees them too); a registered-elsewhere listener not run for ForgetAfter is left out. State, last receive
// and counts come from the database, so they cover every server running the listener.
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

    public async Task<bool> HasListenersAsync(CancellationToken ct) =>
        _listeners.Count > 0 || (await KnownAsync(ct)).Count > 0;

    public async Task<IReadOnlyList<BridgeListenerModel>> ListAsync(CancellationToken ct)
    {
        var known = await KnownAsync(ct);
        var listeners = _listeners
            .Concat(known.Keys.Where(x => !_listeners.Any(y => string.Equals(y.Name, x.Name, StringComparison.Ordinal))))
            .OrderBy(x => x.Name, StringComparer.Ordinal)
            .ToList();
        var lastSeen = known.ToDictionary(x => x.Key.Name, x => x.Value, StringComparer.Ordinal);
        var names = listeners.ConvertAll(x => x.Name);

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

        return [.. listeners.Select(x =>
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
                LastSeenAt = lastSeen.TryGetValue(x.Name, out var seen) ? seen : null,
                Instances = statuses.Count(y => y == BackgroundServiceStatus.Running),
                LastReceiveAt = lastReceive,
                LastErrorAt = lastError,
                Received = values.GetValueOrDefault(BridgeListenerStats.Received(x.Name)),
                Duplicates = values.GetValueOrDefault(BridgeListenerStats.Duplicates(x.Name)),
                Unmapped = values.GetValueOrDefault(BridgeListenerStats.Unmapped(x.Name)),
            };
        }),];
    }

    // Listeners registered by any server, with when one last ran each; those not run for ForgetAfter are left out.
    private async Task<Dictionary<BridgeListenerRegistration, DateTime>> KnownAsync(CancellationToken ct)
    {
        var since = new DateTimeOffset(_time.GetUtcNow().UtcDateTime - BridgeListenerStates.ForgetAfter).ToUnixTimeMilliseconds();
        var rows = await _context.Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith(BridgeListenerStats.IdentityPrefix))
            .Where(x => x.Value >= since)
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(ct);

        var known = new Dictionary<BridgeListenerRegistration, DateTime>();
        foreach (var row in rows)
        {
            if (BridgeListenerStats.ParseIdentity(row.Key) is { } listener && BridgeListenerStats.ToTime(row.Value) is { } seen)
            {
                known[listener] = seen;
            }
        }

        return known;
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
