using Microsoft.EntityFrameworkCore;

namespace Warp.Core.Data;

/// <summary>
/// Compares string keys the way the database compares the key column, for code that folds values by a key in memory
/// and then inserts the keys the database did not return. A key can be built from values whose case is kept (a
/// browser's error names, routes, job types, queue names). SQL Server's default collation ignores case and trailing
/// spaces, so <c>TypeError</c>, <c>typeerror</c> and <c>TypeError </c> are ONE primary key there: an ordinal map that
/// inserts all three fails the save. PostgreSQL and SQLite compare byte for byte, so ordinal is exact there.
/// </summary>
/// <remarks>
/// This is the common shape only. SQL Server's collation also equates spellings this does not (a full-width letter
/// and its ASCII letter, ignorable characters); a writer that cannot afford to fail on those keeps a fallback that
/// asks the database (<see cref="StatisticFold.RefoldAsync"/>). On a SQL Server database with a case-sensitive
/// collation this merges case variants the database would keep apart, which loses no count.
/// </remarks>
internal sealed class StoreKeyComparer : IEqualityComparer<string>
{
    public static readonly StoreKeyComparer IgnoreCaseAndTrailingSpaces = new();

    private StoreKeyComparer()
    {
    }

    public static IEqualityComparer<string> For(DbContext context)
    {
        return context.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) == true
            ? IgnoreCaseAndTrailingSpaces
            : StringComparer.Ordinal;
    }

    public bool Equals(string? x, string? y)
    {
        if (x is null || y is null)
        {
            return x is null && y is null;
        }

        return x.AsSpan().TrimEnd(' ').Equals(y.AsSpan().TrimEnd(' '), StringComparison.OrdinalIgnoreCase);
    }

    public int GetHashCode(string obj)
    {
        return string.GetHashCode(obj.AsSpan().TrimEnd(' '), StringComparison.OrdinalIgnoreCase);
    }
}
