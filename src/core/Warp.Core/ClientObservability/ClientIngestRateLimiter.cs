using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Warp.Core.ClientObservability;

/// <summary>
/// Per-caller fixed-window rate limiter for the public browser ingest endpoint (§8.27) — a spam guard, not
/// a precise limiter. Deliberately IN-MEMORY: the ingest path must never touch the database (that would defeat
/// the point of a lossy diagnostics firehose), so this is not the DB-backed cluster limiter.
/// <para>
/// A caller is its address as <see cref="Key"/> gives it: IPv4 whole, IPv6 by its /64. The tracking table is
/// bounded: at <c>maxTrackedKeys</c> it first prunes windows whose minute has elapsed, then drops the callers
/// seen least recently, down to 90% of the cap. A full table therefore never refuses a new caller; dropping a
/// caller only starts its count again.
/// </para>
/// </summary>
public sealed class ClientIngestRateLimiter
{
    /// <summary>
    /// The service key of the second instance, which counts events per application rather than requests per caller
    /// (<see cref="WarpClientObservabilityOptions.MaxEventsPerApplicationPerMinute"/>).
    /// </summary>
    public const string ApplicationBudgetKey = "warp:client-application-events";

    private const int DefaultMaxTrackedKeys = 100_000;

    private readonly int _perMinute;
    private readonly int _maxTrackedKeys;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private readonly Lock _evictGate = new();

    public ClientIngestRateLimiter(int perMinute, TimeProvider time, int maxTrackedKeys = DefaultMaxTrackedKeys)
    {
        _perMinute = perMinute <= 0 ? int.MaxValue : perMinute;
        _maxTrackedKeys = maxTrackedKeys <= 0 ? DefaultMaxTrackedKeys : maxTrackedKeys;
        _time = time;
    }

    /// <summary>
    /// The rate-limit key of a caller's address: an IPv4 address (or an IPv4-mapped IPv6 one) whole, an IPv6 address
    /// by its /64, which is what one subscriber is usually given, so one caller cannot spread over many budgets.
    /// </summary>
    public static string Key(IPAddress? address)
    {
        if (address == null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);

        return new IPAddress(bytes) + "/64";
    }

    /// <summary>Tries to admit <paramref name="count"/> events for <paramref name="key"/>; false once the per-minute cap is exceeded in the current window.</summary>
    public bool TryAcquire(string key, int count)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        // Bound the tracking table (a public endpoint keyed on caller-chosen addresses must not grow forever). Only pays
        // the O(n) pass at the cap, and then frees a tenth of the table, so the pass is paid once per many new keys.
        if (!_windows.ContainsKey(key) && _windows.Count >= _maxTrackedKeys)
        {
            MakeRoom(now);
        }

        var window = _windows.GetOrAdd(key, _ => new Window { Start = now });

        lock (window.Gate)
        {
            window.LastSeen = now;
            if (now - window.Start >= TimeSpan.FromMinutes(1))
            {
                window.Start = now;
                window.Count = 0;
            }

            if (window.Count + count > _perMinute)
            {
                return false;
            }

            window.Count += count;

            return true;
        }
    }

    // Expired windows first, then the callers seen least recently. Evicting a live window only gives that caller a fresh
    // count, so a full table never turns a new caller away.
    private void MakeRoom(DateTime now)
    {
        lock (_evictGate)
        {
            if (_windows.Count < _maxTrackedKeys)
            {
                return;
            }

            var target = _maxTrackedKeys - Math.Max(1, _maxTrackedKeys / 10);
            var evictable = _windows
                .OrderBy(x => now - x.Value.Start >= TimeSpan.FromMinutes(1) ? 0 : 1)
                .ThenBy(x => x.Value.LastSeen)
                .Select(x => x.Key)
                .Take(Math.Max(0, _windows.Count - target))
                .ToList();

            foreach (var key in evictable)
            {
                _windows.TryRemove(key, out _);
            }
        }
    }

    private sealed class Window
    {
        public object Gate { get; } = new();

        public DateTime Start { get; set; }

        public DateTime LastSeen { get; set; }

        public int Count { get; set; }
    }
}
