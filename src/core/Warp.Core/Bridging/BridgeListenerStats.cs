using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;

namespace Warp.Core.Bridging;

// What the Listeners page reads, kept on existing surfaces (no table of its own):
// - counts are Counter rows (§6.2: off the worker path, so written directly), folded into Statistic rows by
//   CounterAggregator and summed with the not-yet-folded counters on read. Received is written in the save that
//   creates the jobs, so it is exact; duplicates and unmapped follow in one small save after the batch.
// - last receive and last receive error are two Statistic gauges per listener holding unix milliseconds. Every
//   server writes them; a write only ever moves a gauge forward, so servers never undo each other.
// Keys end with the listener name, which may itself contain ':'.
internal static class BridgeListenerStats
{
    public const string CounterPrefix = "bridge:";
    public const string GaugePrefix = "bridgestate:";

    public static string Received(string listener) => $"{CounterPrefix}received:{listener}";

    public static string Duplicates(string listener) => $"{CounterPrefix}duplicate:{listener}";

    public static string Unmapped(string listener) => $"{CounterPrefix}unmapped:{listener}";

    public static string LastReceive(string listener) => $"{GaugePrefix}last-receive:{listener}";

    public static string LastError(string listener) => $"{GaugePrefix}last-error:{listener}";

    public static void Count(DbContext context, string key, int value)
    {
        if (value > 0)
        {
            context.Set<Counter>().Add(new Counter { Key = key, Value = value });
        }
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

    public static DateTime? ToTime(long? unixMilliseconds) =>
        unixMilliseconds is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;
}
