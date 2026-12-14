using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Warp.Provider.Sqlite;

// Quoted identifiers from the resolved model. Never schema-qualified: SQLite has no schemas. The model keeps a configured
// schema (Warp's default "warp"), and EF Core's SQLite provider leaves it out of every statement and migration it
// generates, so the provider leaves it out too (SqliteSchemaTests).
internal static class SqliteNames
{
    public static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    public static string Table(IEntityType entity) =>
        Quote(entity.GetTableName() ?? throw new InvalidOperationException($"{entity.ClrType.Name} has no resolved table name."));

    public static string Column(IEntityType entity, string property) =>
        Quote(entity.FindProperty(property)?.GetColumnName()
            ?? throw new InvalidOperationException($"{entity.ClrType.Name}.{property} has no resolved column name."));
}
