using Microsoft.EntityFrameworkCore.Metadata;
using Shouldly;

namespace Warp.Tests.Helpers;

/// <summary>
/// Holds a recorder's record to the stored entity's column lengths, read from the EF model: every string property of
/// <typeparamref name="TRecord"/> that is stored in a same-named, length-limited column of <typeparamref name="TEntity"/>
/// must fit it. A bounded field the test left null fails too (unless listed), so a field added to the record and the
/// table later is checked as soon as it exists.
/// </summary>
internal static class ColumnFit
{
    public static void ShouldFitColumns<TRecord, TEntity>(this TRecord record, IModel model, params string[] mayBeNull)
        where TRecord : class
    {
        var entity = model.FindEntityType(typeof(TEntity)).ShouldNotBeNull();
        var bounded = typeof(TRecord).GetProperties()
            .Where(x => x.PropertyType == typeof(string))
            .Select(x => (Property: x, Column: entity.FindProperty(x.Name)))
            .Where(x => x.Column?.GetMaxLength() is not null)
            .ToList();

        bounded.ShouldNotBeEmpty();
        foreach (var (property, column) in bounded)
        {
            var value = (string?)property.GetValue(record);
            var max = column!.GetMaxLength()!.Value;
            if (value is null)
            {
                mayBeNull.ShouldContain(property.Name, $"{typeof(TRecord).Name}.{property.Name} is stored in a {max}-character column: fill it in the test so its cap is checked.");

                continue;
            }

            value.Length.ShouldBeLessThanOrEqualTo(max, $"{typeof(TRecord).Name}.{property.Name} must fit {typeof(TEntity).Name}.{column.Name} ({max} characters)");
        }
    }
}
