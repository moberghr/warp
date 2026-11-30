namespace Warp.Core.Services;

// How the job list matches a type or handler name (§8.35). Exact by default. With AnyVersion, an assembly-qualified
// name given WITHOUT a version (`Shop.Send, Shop`, how the topology names a node) becomes a LIKE pattern that
// accepts any `, Version=…, Culture=…, PublicKeyToken=…` after each assembly name, generic arguments included:
// `Shop.Send, Shop%`, `Shop.Handler`1[[Shop.Msg, Shop%]], Shop%`. The LIKE metacharacters in the name are escaped.
internal readonly record struct TypeMatch(string? Pattern)
{
    public const string Escape = "\\";

    public static TypeMatch For(string value, bool anyVersion)
    {
        if (!anyVersion || !value.Contains(", ", StringComparison.Ordinal) || value.Contains("Version=", StringComparison.Ordinal))
        {
            return new TypeMatch(null);
        }

        var escaped = value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal);

        return new TypeMatch(escaped.Replace("]", "%]", StringComparison.Ordinal) + "%");
    }
}
