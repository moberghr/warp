using System.Globalization;

namespace Warp.Core.ClientObservability;

/// <summary>One validated URL pattern of <see cref="WarpClientObservabilityOptions.RedactUrl"/> (§8.27).</summary>
public sealed class ClientUrlRule
{
    private const int MaxLength = 256;

    // The name replaces values as short as six characters, so a long one would make the text of a batch grow.
    private const int MaxNameLength = 32;

    private ClientUrlRule(string template, ClientUrlRuleSegment[] segments)
    {
        Template = template;
        Segments = segments;
    }

    /// <summary>The pattern as registered; a matching value is stored as this text.</summary>
    public string Template { get; }

    internal ClientUrlRuleSegment[] Segments { get; }

    internal static ClientUrlRule Parse(string pattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        if (pattern.Length > MaxLength)
        {
            throw Invalid(pattern, string.Create(CultureInfo.InvariantCulture, $"it is longer than {MaxLength} characters"));
        }

        if (pattern[0] != '/')
        {
            throw Invalid(pattern, "it must start with '/' (a path only, without scheme, host or query string)");
        }

        var template = pattern.TrimEnd('/');
        var texts = template.Split('/')[1..];
        var segments = texts
            .Select((x, i) => ParseSegment(pattern, x, isFirst: i == 0, isLast: i == texts.Length - 1))
            .ToArray();

        if (Array.TrueForAll(segments, x => x.Kind == ClientUrlRuleSegmentKind.Literal))
        {
            throw Invalid(pattern, "it has no {parameter}, so there is nothing to redact");
        }

        return new ClientUrlRule(template, segments);
    }

    private static ClientUrlRuleSegment ParseSegment(string pattern, string text, bool isFirst, bool isLast)
    {
        if (!text.StartsWith('{') || !text.EndsWith('}'))
        {
            return new ClientUrlRuleSegment(ClientUrlRuleSegmentKind.Literal, text, ParseLiteral(pattern, text));
        }

        if (isFirst)
        {
            throw Invalid(pattern, "its first segment must be literal, or it would match every path");
        }

        var name = text[1..^1];
        var isCatchAll = name.StartsWith("**", StringComparison.Ordinal);
        if (isCatchAll && !isLast)
        {
            throw Invalid(pattern, $"'{text}' must be the last segment");
        }

        if (!IsParameterName(isCatchAll ? name[2..] : name))
        {
            throw Invalid(pattern, $"'{text}' is not a parameter of at most 32 letters, digits, '_' or '-'; use {{name}} or a last {{**name}}, without constraint, default value or '?'");
        }

        return new ClientUrlRuleSegment(isCatchAll ? ClientUrlRuleSegmentKind.CatchAll : ClientUrlRuleSegmentKind.Parameter, text, string.Empty);
    }

    private static string ParseLiteral(string pattern, string text)
    {
        if (text.Length == 0)
        {
            throw Invalid(pattern, "it has an empty segment");
        }

        if (text.Any(x => char.IsWhiteSpace(x) || char.IsControl(x) || "{}*?#\"<>`\\".Contains(x, StringComparison.Ordinal)))
        {
            throw Invalid(pattern, $"'{text}' mixes literal text with a character that is not allowed there; a parameter must be a whole segment");
        }

        // A URL is split at separators and loses its dot segments before it is compared, so this would silently
        // match nothing.
        var literal = Uri.UnescapeDataString(text);
        if (literal is "." or ".." || literal.AsSpan().ContainsAny('/', '\\'))
        {
            throw Invalid(pattern, $"'{text}' is a dot segment or holds an encoded separator");
        }

        return literal;
    }

    private static bool IsParameterName(string name)
        => name.Length is > 0 and <= MaxNameLength && name.All(x => char.IsAsciiLetterOrDigit(x) || x is '_' or '-');

    private static ArgumentException Invalid(string pattern, string reason)
        => new($"The URL pattern '{pattern}' is not valid: {reason}.", nameof(pattern));
}
