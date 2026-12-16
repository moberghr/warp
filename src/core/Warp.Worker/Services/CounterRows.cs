using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Services;

namespace Warp.Worker.Services;

internal static class CounterRows
{
    /// <summary>
    /// Takes what is buffered and writes it as <see cref="Counter"/> rows, one per key. Returns the keys written. A
    /// failed write puts the increments back and throws.
    /// </summary>
    public static async Task<int> WriteBufferedAsync(WarpCounterBuffer buffer, DbContext context, CancellationToken ct)
    {
        var pending = buffer.Drain();
        if (pending.Count == 0)
        {
            return 0;
        }

        try
        {
            foreach (var (key, value) in pending)
            {
                foreach (var chunk in Split(value))
                {
                    context.Set<Counter>().Add(new Counter { Key = key, Value = chunk });
                }
            }

            await context.SaveChangesAsync(ct);
        }
        catch
        {
            // The drain already took these out of the buffer, so a failure anywhere in the write would
            // lose them outright — a transient connection reset in a perfectly healthy process, well
            // outside the documented trade (an UNGRACEFUL exit may lose one interval). Counters are
            // additive and the keys re-merge, so handing them back is exact: the next flush writes this
            // interval's increments summed with the following one's.
            //
            // The whole write is covered, not just SaveChanges: adding to the context can throw too. The
            // callers resolve the context before this drains, so a failure there takes nothing.
            buffer.AddRange(pending);

            throw;
        }

        return pending.Count;
    }

    /// <summary>
    /// Counter.Value is an int while the buffer accumulates a long, so a key that summed past
    /// int.MaxValue within one interval is emitted as several rows. Counters are additive, so the
    /// fold produces the same total either way. Realistically unreachable — a duration-sum key would
    /// need billions of milliseconds in one interval — but silently truncating a metric is worse
    /// than a second row.
    /// </summary>
    private static IEnumerable<int> Split(long value)
    {
        while (value > int.MaxValue)
        {
            yield return int.MaxValue;
            value -= int.MaxValue;
        }

        while (value < int.MinValue)
        {
            yield return int.MinValue;
            value -= int.MinValue;
        }

        if (value != 0)
        {
            yield return (int)value;
        }
    }
}
