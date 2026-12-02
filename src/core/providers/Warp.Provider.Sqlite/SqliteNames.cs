using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Warp.Provider.Sqlite;

// Quoted identifiers from the resolved model. Never schema-qualified: SQLite has no schemas, and EF Core's SQLite
// provider drops a configured one from the model (the startup check refuses one anyway).
internal static class SqliteNames
{
    public static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    public static string Table(IEntityType entity) =>
        Quote(entity.GetTableName() ?? throw new InvalidOperationException($"{entity.ClrType.Name} has no resolved table name."));

    public static string Column(IEntityType entity, string property) =>
        Quote(entity.FindProperty(property)?.GetColumnName()
            ?? throw new InvalidOperationException($"{entity.ClrType.Name}.{property} has no resolved column name."));
}
