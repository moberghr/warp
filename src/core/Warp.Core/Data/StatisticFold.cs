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
    /// Whether the sums of a staged save that failed can be folded again: only inside a transaction in which EF rolled
    /// the failed save back to its automatic savepoint. The refold takes several saves and the caller deletes the
    /// sources after them, so all of it must commit or roll back together: without a transaction each save commits on
    /// its own, and a later failure would leave sums folded whose sources are folded again next time. Without
    /// savepoints (SQL Server with <c>MultipleActiveResultSets</c>, or a caller that turned them off) the statements
    /// before the failing one stay applied, and folding again would count them twice. The server task host always runs
    /// these passes in a transaction (<c>LocksWithTransaction</c>).
    /// </summary>
    public static bool CanRefold(DbContext context)
    {
        var transaction = context.Database.CurrentTransaction;

        return transaction is not null && context.Database.AutoSavepointsEnabled && transaction.SupportsSavepoints;
    }

    /// <summary>
    /// The fallback after a staged save failed on a key collision (<paramref name="isCollision"/>) and
    /// <paramref name="context"/>'s tracker was cleared; the caller checks <see cref="CanRefold"/> first. Only an
    /// insert can collide with a key the comparer did not match (SQL Server equates spellings beyond case and trailing
    /// spaces), so the sums of stored rows are saved together again and the new keys are inserted in halves: a half
    /// that fails is split again, so one colliding key costs about log2(n) saves, not one per key. A key left alone is
    /// read by the database's own comparison and added to the row it collides with. Any other failure propagates, so
    /// the caller's transaction rolls back and nothing is lost. Returns how many keys were refused even alone (their
    /// sums are lost).
    /// </summary>
    public static async Task<int> RefoldAsync(
        DbContext context,
        IReadOnlyDictionary<string, long> sums,
        Func<DbUpdateException, bool> isCollision,
        CancellationToken ct)
    {
        var missing = await StageAsync(context, sums, insertMissing: false, ct);
        await context.SaveChangesAsync(ct);
        context.ChangeTracker.Clear();

        return await InsertAsync(context, sums, missing, isCollision, ct);
    }

    private static async Task<int> InsertAsync(
        DbContext context,
        IReadOnlyDictionary<string, long> sums,
        List<string> keys,
        Func<DbUpdateException, bool> isCollision,
        CancellationToken ct)
    {
        if (keys.Count == 0)
        {
            return 0;
        }

        if (keys.Count == 1)
        {
            return await InsertOneAsync(context, keys[0], sums[keys[0]], isCollision, ct);
        }

        // Staged again rather than inserted blind: a key that collides with a row an earlier half stored is matched
        // by the read and added to it.
        var part = keys.ToDictionary(x => x, x => sums[x], StoreKeyComparer.For(context));
        await StageAsync(context, part, insertMissing: true, ct);
        try
        {
            await context.SaveChangesAsync(ct);
            context.ChangeTracker.Clear();

            return 0;
        }
        catch (DbUpdateException ex) when (isCollision(ex))
        {
            context.ChangeTracker.Clear();
        }

        var half = keys.Count / 2;

        return await InsertAsync(context, sums, keys[..half], isCollision, ct)
            + await InsertAsync(context, sums, keys[half..], isCollision, ct);
    }

    // A collision does not prove the key is refused. The aggregator and the rollup hold different leases, so another
    // writer can have stored it after the read: the second read finds that row and adds to it. Only a key the database
    // refuses and still does not return is given up.
    private static async Task<int> InsertOneAsync(
        DbContext context,
        string key,
        long sum,
        Func<DbUpdateException, bool> isCollision,
        CancellationToken ct)
    {
        if (await TryFoldOneAsync(context, key, sum, insertMissing: true, isCollision, ct))
        {
            return 0;
        }

        return await TryFoldOneAsync(context, key, sum, insertMissing: false, isCollision, ct) ? 0 : 1;
    }

    private static async Task<bool> TryFoldOneAsync(
        DbContext context,
        string key,
        long sum,
        bool insertMissing,
        Func<DbUpdateException, bool> isCollision,
        CancellationToken ct)
    {
        var stat = await context.Set<Statistic>()
            .Where(x => x.Key == key)
            .FirstOrDefaultAsync(ct);

        if (stat is null && !insertMissing)
        {
            return false;
        }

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

            return true;
        }
        catch (DbUpdateException ex) when (isCollision(ex))
        {
            return false;
        }
        finally
        {
            context.ChangeTracker.Clear();
        }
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
