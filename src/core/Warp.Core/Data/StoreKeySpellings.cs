using Microsoft.EntityFrameworkCore;

namespace Warp.Core.Data;

/// <summary>
/// Gives every name read out of <c>Statistic</c> / <c>Counter</c> keys one spelling per name the database holds as
/// one: the first spelling seen. On SQL Server "MyJob" and "myjob" are one key there, but different keys (another
/// outcome, tier or application) can each be stored with their own spelling, and unaggregated <c>Counter</c> rows keep
/// whatever each writer sent; passing every parsed name (and every name a caller asks for) through <see cref="Of"/>
/// lets the ordinary ordinal dictionaries, tuples and groupings downstream treat them as the database does. On
/// PostgreSQL and SQLite keys compare exactly and <see cref="Of"/> returns its argument. Read <c>Statistic</c> rows
/// before <c>Counter</c> rows so the stored spelling is the one shown. One instance per query: it is not thread-safe.
/// </summary>
internal sealed class StoreKeySpellings
{
    private readonly Dictionary<string, string> _first;

    private StoreKeySpellings(IEqualityComparer<string> comparer)
        => _first = new Dictionary<string, string>(comparer);

    public static StoreKeySpellings For(DbContext context) => new(StoreKeyComparer.For(context));

    public string Of(string name)
    {
        if (_first.TryGetValue(name, out var spelling))
        {
            return spelling;
        }

        _first[name] = name;

        return name;
    }
}
