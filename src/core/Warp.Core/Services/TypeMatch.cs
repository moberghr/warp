namespace Warp.Core.Services;

// How the job list matches a type or handler name (§8.35). Exact by default. With AnyVersion, an assembly-qualified
// name given WITHOUT a version (`Shop.Send, Shop`, how the topology names a node) becomes a LIKE pattern that
// accepts any `, Version=…, Culture=…, PublicKeyToken=…` after each assembly name, generic arguments included:
// `Shop.Send, Shop%`, `Shop.Handler`1[[Shop.Msg, Shop%]%], Shop%`. The LIKE metacharacters in the name are escaped.
internal readonly record struct TypeMatch(string? Pattern)
{
    public const string Escape = "\\";

    public static TypeMatch For(string value, bool anyVersion)
    {
        if (!anyVersion || !value.Contains(", ", StringComparison.Ordinal) || value.Contains("Version=", StringComparison.Ordinal))
        {
            return new TypeMatch(null);
        }

        return new TypeMatch(AnyVersionPattern(value));
    }

    // A job TYPE given without any assembly part (no comma at all: `Shop.Send`) is the short name an issue's culprit
    // and the telemetry carry (WarpTelemetry.GetShortTypeName: the stored name up to its first comma), while the job
    // row stores the assembly-qualified name (#478). Such a name also matches every stored type that continues with
    // a comma right after it, `Shop.Send,%`: the exact inverse of that cut, so `Shop.SendLater, …`, a nested
    // `Shop.Send+Step, …` and a generic `Shop.Send`1[[…` are other types and do not match. The caller keeps the
    // exact comparison beside it (a type stored without an assembly). Null for a name that has a comma: it carries
    // its assembly and is matched as before.
    public static string? ShortNamePattern(string value)
    {
        if (value.Length == 0 || value.Contains(',', StringComparison.Ordinal))
        {
            return null;
        }

        return EscapeLiteral(value) + ",%";
    }

    // The version wildcard goes before each `]` that closes a `[` of the name (a generic argument list or an argument)
    // and at the end. A name whose brackets do not pair is not a type name and is matched exactly (null): a wildcard
    // only ever follows literal text of the name, never starts the pattern.
    private static string? AnyVersionPattern(string value)
    {
        var pattern = new System.Text.StringBuilder(value.Length + 8);
        var depth = 0;
        foreach (var c in value)
        {
            switch (c)
            {
                case '[':
                    depth++;
                    pattern.Append("\\[");
                    break;
                case ']' when depth == 0:
                    return null;
                case ']':
                    depth--;
                    pattern.Append("%]");
                    break;
                case '\\' or '%' or '_':
                    pattern.Append('\\').Append(c);
                    break;
                default:
                    pattern.Append(c);
                    break;
            }
        }

        return depth == 0 ? pattern.Append('%').ToString() : null;
    }

    // `[` opens a character class on SQL Server; the other two providers read the escaped bracket as itself.
    private static string EscapeLiteral(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal);
}
