using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;

namespace Warp.Core.Data;

/// <summary>
/// Adds summed values to <see cref="Statistic"/> rows by key, for the passes that fold many keys at once
/// (<c>CounterAggregator</c>, <c>StatisticRollup</c>). Keys are matched as the database compares them
/// (<see cref="StoreKeyComparer"/>), so two spellings the primary key treats as one never both insert.
/// </summary>
internal static class StatisticFold
{
    /// <summary>
    /// Sums values per key, matching keys as <paramref name="context"/>'s database does. A key folded from several
    /// spellings keeps the first one seen, which is the spelling a new row is stored with.
    /// </summary>
    public static Dictionary<string, long> Sum<T>(DbContext context, IEnumerable<T> items, Func<T, string> key, Func<T, long> value)
    {
        var sums = new Dictionary<string, long>(StoreKeyComparer.For(context));
        foreach (var item in items)
        {
            var itemKey = key(item);
            sums[itemKey] = sums.GetValueOrDefault(itemKey) + value(item);
        }

        return sums;
    }

    /// <summary>
    /// Stages each sum onto <paramref name="context"/>: added to the stored row the database matches it with, or a
    /// new row. One read for every key; the caller saves.
    /// </summary>
    public static Task StageAsync(DbContext context, IReadOnlyDictionary<string, long> sums, CancellationToken ct)
        => StageAsync(context, sums, insertMissing: true, ct);

    /// <summary>
    /// The fallback after a staged save failed and <paramref name="context"/>'s tracker was cleared. Only an insert
    /// can collide with a key the comparer did not match (SQL Server equates spellings beyond case and trailing
    /// spaces), so the sums of stored rows are saved together again and only the new keys go one by one, each read by
    /// the database's own comparison: a key that collides with a row saved just before it is added to that row.
    /// Inside a transaction each failed save rolls back to its own savepoint. A key whose save still fails is skipped
    /// and its sum is lost; the return value is how many were.
    /// </summary>
    public static async Task<int> RefoldAsync(DbContext context, IReadOnlyDictionary<string, long> sums, CancellationToken ct)
    {
        var missing = await StageAsync(context, sums, insertMissing: false, ct);
        await context.SaveChangesAsync(ct);
        context.ChangeTracker.Clear();

        var refused = 0;
        foreach (var key in missing)
        {
            var sum = sums[key];
            var stat = await context.Set<Statistic>()
                .Where(x => x.Key == key)
                .FirstOrDefaultAsync(ct);

            if (stat is null)
            {
                context.Set<Statistic>().Add(new Statistic { Key = key, Value = sum });
            }
            else
            {
                stat.Value += sum;
            }

            try
            {
                await context.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                refused++;
            }

            // Nothing stays tracked between keys: the next key's read must come from the database, and a refused
            // row must not be inserted again by the next save.
            context.ChangeTracker.Clear();
        }

        return refused;
    }

    private static async Task<List<string>> StageAsync(DbContext context, IReadOnlyDictionary<string, long> sums, bool insertMissing, CancellationToken ct)
    {
        var keys = sums.Keys.ToList();
        var stored = await context.Set<Statistic>()
            .Where(x => keys.Contains(x.Key))
            .ToListAsync(ct);

        // TryAdd: a database whose collation is stricter than the comparer can hold two rows the comparer equates.
        // The sum then goes to the first, which loses nothing.
        var byKey = new Dictionary<string, Statistic>(StoreKeyComparer.For(context));
        foreach (var row in stored)
        {
            byKey.TryAdd(row.Key, row);
        }

        var missing = new List<string>();
        foreach (var (key, sum) in sums)
        {
            if (byKey.TryGetValue(key, out var stat))
            {
                stat.Value += sum;

                continue;
            }

            missing.Add(key);
            if (insertMissing)
            {
                var added = new Statistic { Key = key, Value = sum };
                context.Set<Statistic>().Add(added);
                byKey.Add(key, added);
            }
        }

        return missing;
    }
}
