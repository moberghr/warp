using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;

namespace Warp.Core.Bridging;

// Listener facts of the Queues page that are state, not counts (the counts are BridgeQueueKeys): two Statistic gauges
// per listener, last receive and last receive error, holding unix milliseconds; and the listener's identity row. Every
// server writes them; a write only ever moves a value forward, so servers never undo each other. Gauge keys end with
// the listener name, which may itself contain ':'.
internal static class BridgeListenerStats
{
    public const string GaugePrefix = "bridgestate:";

    // A listener's identity, so a process without the listener (a dashboard-only host) can list it: one Statistic
    // row per listener whose KEY carries the dimensions, as other Statistic keys carry a queue or a type, and whose
    // value is when a server last ran it (unix ms). Segments are URL-escaped, so ':' in a name or address is safe.
    public const string IdentityPrefix = "bridgelistener:";

    // SQL Server keys a string primary key as nvarchar(450); a longer identity is not registered.
    public const int MaxKeyLength = 450;

    // A running listener re-registers this often, so the page tells one that still runs somewhere from one removed.
    public static readonly TimeSpan RegistrationInterval = TimeSpan.FromHours(1);

    // The last-receive gauge is one shared Statistic row per listener: written at most this often, not on every receive.
    public static readonly TimeSpan LastReceiveInterval = TimeSpan.FromSeconds(15);

    public static string LastReceive(string listener) => $"{GaugePrefix}last-receive:{listener}";

    public static string LastError(string listener) => $"{GaugePrefix}last-error:{listener}";

    // Queue depth, per queue (not per listener): the latest poll by any server wins.
    public static readonly TimeSpan DepthInterval = TimeSpan.FromMinutes(1);

    public static string Depth(string queueId) => $"{GaugePrefix}depth:{queueId}";

    public static string InFlight(string queueId) => $"{GaugePrefix}inflight:{queueId}";

    public static string OldestAge(string queueId) => $"{GaugePrefix}oldest-age-ms:{queueId}";

    public static string DepthAt(string queueId) => $"{GaugePrefix}depth-at:{queueId}";

    public static string Identity(BridgeListenerRegistration listener) =>
        IdentityPrefix + string.Join(':', Uri.EscapeDataString(listener.Name), Uri.EscapeDataString(listener.Kind), Uri.EscapeDataString(listener.Address), Uri.EscapeDataString(listener.Queue ?? string.Empty));

    // One row per job type a listener's mapper produces, so a process without the listener (a dashboard-only host)
    // draws the topology's receive edges: same shape as the identity, plus the job type as the topology names it.
    public const string JobTypePrefix = "bridgelistenerjob:";

    public static string JobType(BridgeListenerRegistration listener, string jobType) =>
        JobTypePrefix + string.Join(':', Uri.EscapeDataString(listener.Name), Uri.EscapeDataString(listener.Kind), Uri.EscapeDataString(listener.Address), Uri.EscapeDataString(jobType));

    public static BridgeListenerJobType? ParseJobType(string key)
    {
        if (!key.StartsWith(JobTypePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = key[JobTypePrefix.Length..].Split(':');

        return parts.Length == 4
            ? new BridgeListenerJobType(Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1]), Uri.UnescapeDataString(parts[2]), Uri.UnescapeDataString(parts[3]))
            : null;
    }

    // A queue or topic a bridge sends to, so a process without the send registration lists it: same shape as a
    // listener's identity, value = when a send to it was last recorded.
    public const string SendIdentityPrefix = "bridgesend:";

    public static string SendIdentity(string kind, string address) =>
        SendIdentityPrefix + Uri.EscapeDataString(kind) + ":" + Uri.EscapeDataString(address);

    public static (string Kind, string Address)? ParseSendIdentity(string key)
    {
        if (!key.StartsWith(SendIdentityPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = key[SendIdentityPrefix.Length..].Split(':');

        return parts.Length == 2 ? (Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1])) : null;
    }

    public static BridgeListenerRegistration? ParseIdentity(string key)
    {
        if (!key.StartsWith(IdentityPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = key[IdentityPrefix.Length..].Split(':');
        if (parts.Length != 4)
        {
            return null;
        }

        var queue = Uri.UnescapeDataString(parts[3]);

        return new BridgeListenerRegistration(Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1]), Uri.UnescapeDataString(parts[2]), queue.Length == 0 ? null : queue, []);
    }

    // Moves the gauge to `at` unless it already holds a later time. One statement when the row exists.
    public static async Task MarkAsync(DbContext context, string key, DateTime at, CancellationToken ct)
    {
        var value = new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var moved = await context.Set<Statistic>()
            .Where(x => x.Key == key)
            .Where(x => x.Value < value)
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.Value, value), ct);
        if (moved > 0 || await context.Set<Statistic>().AnyAsync(x => x.Key == key, ct))
        {
            return;
        }

        context.Set<Statistic>().Add(new Statistic { Key = key, Value = value });
        try
        {
            await context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another server inserted it first, with a time as fresh as ours.
            context.ChangeTracker.Clear();
        }
    }

    // Overwrites the gauge (the latest reading wins); one statement when the row exists.
    public static async Task SetAsync(DbContext context, string key, long value, CancellationToken ct)
    {
        var updated = await context.Set<Statistic>()
            .Where(x => x.Key == key)
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.Value, value), ct);
        if (updated > 0)
        {
            return;
        }

        context.Set<Statistic>().Add(new Statistic { Key = key, Value = value });
        try
        {
            await context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another server inserted it first with a reading as fresh as ours.
            context.ChangeTracker.Clear();
        }
    }

    public static DateTime? ToTime(long? unixMilliseconds) =>
        unixMilliseconds is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;
}
