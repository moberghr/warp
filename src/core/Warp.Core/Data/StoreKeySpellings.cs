using Microsoft.EntityFrameworkCore;
using Warp.Core.Services;

namespace Warp.Core.Data;

/// <summary>
/// Gives every name read out of <c>Statistic</c> / <c>Counter</c> keys one spelling per name the database holds as
/// one: the first spelling seen. On SQL Server "MyJob" and "myjob" are one key there, but different keys (another
/// outcome, tier or application) can each be stored with their own spelling, and unaggregated <c>Counter</c> rows keep
/// whatever each writer sent; passing every parsed name (and every name a caller asks for) through <see cref="Of"/>
/// lets the ordinary ordinal dictionaries, tuples and groupings downstream treat them as the database does. On
/// PostgreSQL and SQLite keys compare exactly and <see cref="Of"/> returns its argument. Read <c>Statistic</c> rows
/// before <c>Counter</c> rows so the stored spelling is the one shown. One instance per query: it is not thread-safe.
/// Names match ignoring case only: a space inside a key is significant to the database (<see cref="StoreKeyComparer.ForNames"/>,
/// which also says why queue names ignore trailing spaces).
/// A name keeps its own spelling per <see cref="StoreKeyDimension"/>: names of different kinds are never matched.
/// </summary>
internal sealed class StoreKeySpellings
{
    private readonly IEqualityComparer<string> _names;
    private readonly IEqualityComparer<string> _queues;
    private readonly Dictionary<StoreKeyDimension, Dictionary<string, string>> _first = [];

    public StoreKeySpellings(IEqualityComparer<string> names, IEqualityComparer<string> queues)
    {
        _names = names;
        _queues = queues;
    }

    public static StoreKeySpellings For(DbContext context) => new(StoreKeyComparer.ForNames(context), StoreKeyComparer.For(context));

    public string Of(StoreKeyDimension dimension, string name)
    {
        if (!_first.TryGetValue(dimension, out var first))
        {
            first = new Dictionary<string, string>(dimension == StoreKeyDimension.Queue ? _queues : _names);
            _first[dimension] = first;
        }

        if (first.TryGetValue(name, out var spelling))
        {
            return spelling;
        }

        first[name] = name;

        return name;
    }

    public string? OfApplication(string? name) => name is null ? null : Of(StoreKeyDimension.Application, name);

    /// <summary>
    /// A whole key with every segment in one spelling. A segment is matched under the segments before it, so names of
    /// different kinds never meet; a queue's name is the same in the wait and the backlog families, which the Counters
    /// page shows as one row.
    /// </summary>
    public string OfKey(string key)
    {
        var segments = key.Split(':');
        var path = Of(StoreKeyDimension.Counter, segments[0]);
        var queueAt = path switch
        {
            QueueWaitKeys.Prefix or QueueBacklogKeys.Prefix => 1,
            QueueWaitKeys.AppPrefix => 2,
            _ => 0,
        };

        for (var i = 1; i < segments.Length; i++)
        {
            var segment = i == queueAt ? Of(StoreKeyDimension.Queue, segments[i]) : segments[i];
            path = Of(StoreKeyDimension.Counter, $"{path}:{segment}");
        }

        return path;
    }
}
