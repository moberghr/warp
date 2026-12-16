using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Warp.Core.ClientObservability;

/// <summary>
/// One validated URL pattern of <see cref="WarpClientObservabilityOptions.RedactUrl"/> (§8.27), compiled once.
/// <see cref="Expression"/> is the single matching implementation: the server runs it at ingest and the shipped
/// browser script runs the same source, so it may only use syntax that .NET (non-backtracking) and JavaScript
/// read the same way: no lookarounds, no backreferences.
/// </summary>
public sealed class ClientUrlRule
{
    private const int MaxLength = 256;

    // A path separator: plain, JSON-escaped (\/ or \u002F), or percent-encoded at any depth (%2F, %252F), because
    // a URL is often carried inside a JSON text or another URL's query string.
    private const string Separator = @"(?:\\?/|\\u002F|%(?:25)*2F)";

    // A parameter takes everything up to the next separator, query, fragment or end of the URL.
    private const string Parameter = """[^/?#\x00-\x20"<>`]+""";

    private const string Remainder = """[^?#\x00-\x20"<>`]*""";

    private ClientUrlRule(string template, int segmentCount, string expression)
    {
        Template = template;
        SegmentCount = segmentCount;
        Expression = expression;

        // Non-backtracking: this runs on a public endpoint over caller-supplied strings, so it must stay linear. That
        // also makes a timeout pointless, so a host's REGEX_DEFAULT_MATCH_TIMEOUT is not taken over.
        Regex = new Regex(expression, RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Regex.InfiniteMatchTimeout);
    }

    /// <summary>The pattern as registered; a matching value is stored as this text.</summary>
    public string Template { get; }

    /// <summary>The regular expression source, matched ignoring case.</summary>
    public string Expression { get; }

    internal int SegmentCount { get; }

    internal Regex Regex { get; }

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
        var segments = template.Split('/')[1..];
        var expression = new StringBuilder();
        var hasParameter = false;

        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            expression.Append(Separator);
            if (i > 0)
            {
                expression.Append('+');
            }

            if (segment.StartsWith('{') && segment.EndsWith('}'))
            {
                if (i == 0)
                {
                    throw Invalid(pattern, "its first segment must be literal, or it would match every path");
                }

                var name = segment[1..^1];
                var isCatchAll = name.StartsWith("**", StringComparison.Ordinal);
                if (isCatchAll && i != segments.Length - 1)
                {
                    throw Invalid(pattern, $"'{segment}' must be the last segment");
                }

                if (!IsParameterName(isCatchAll ? name[2..] : name))
                {
                    throw Invalid(pattern, $"'{segment}' is not a parameter; use {{name}} or a last {{**name}}, without constraint, default value or '?'");
                }

                hasParameter = true;
                expression.Append(isCatchAll ? Remainder : Parameter);

                continue;
            }

            AppendLiteral(expression, pattern, segment);
        }

        if (!hasParameter)
        {
            throw Invalid(pattern, "it has no {parameter}, so there is nothing to redact");
        }

        return new ClientUrlRule(template, segments.Length, MakeCatchAllOptional(expression.ToString(), segments));
    }

    // /orders/{key}/{**rest} also covers /orders/SECRET on its own. Not after a literal: /share/{**path} would
    // then match the start of /shared.
    private static string MakeCatchAllOptional(string expression, string[] segments)
    {
        if (!segments[^1].StartsWith("{**", StringComparison.Ordinal) || !segments[^2].StartsWith('{'))
        {
            return expression;
        }

        var tail = $"{Separator}+{Remainder}";

        return $"{expression[..^tail.Length]}(?:{tail})?";
    }

    private static void AppendLiteral(StringBuilder expression, string pattern, string segment)
    {
        if (segment.Length == 0)
        {
            throw Invalid(pattern, "it has an empty segment");
        }

        if (segment.Any(x => char.IsWhiteSpace(x) || char.IsControl(x) || "{}*?#\"<>`\\".Contains(x, StringComparison.Ordinal)))
        {
            throw Invalid(pattern, $"'{segment}' mixes literal text with a character that is not allowed there; a parameter must be a whole segment");
        }

        // Every character also matches its percent-encoded form: a browser keeps %73 for 's' as it was typed,
        // and the server still routes it.
        foreach (var rune in Uri.UnescapeDataString(segment).EnumerateRunes())
        {
            var encoded = new[] { Rune.ToLowerInvariant(rune), Rune.ToUpperInvariant(rune) }
                .Distinct()
                .SelectMany(Encoded);

            expression
                .Append("(?:")
                .Append(Escaped(rune))
                .Append('|')
                .AppendJoin('|', encoded)
                .Append(')');
        }
    }

    private static IEnumerable<string> Encoded(Rune rune)
    {
        yield return PercentEncoded(rune);

        // A JSON writer may spell anything but plain letters and digits as \uXXXX.
        if (!rune.IsAscii || !Rune.IsLetterOrDigit(rune))
        {
            yield return string.Concat(rune.ToString().Select(x => string.Create(CultureInfo.InvariantCulture, $@"\\u{(int)x:X4}")));
        }
    }

    private static string PercentEncoded(Rune rune)
    {
        Span<byte> utf8 = stackalloc byte[4];
        var length = rune.EncodeToUtf8(utf8);
        var result = new StringBuilder();
        foreach (var value in utf8[..length])
        {
            result.Append(CultureInfo.InvariantCulture, $"%(?:25)*{value:X2}");
        }

        return result.ToString();
    }

    private static string Escaped(Rune rune)
    {
        if (rune.IsAscii && Rune.IsLetterOrDigit(rune))
        {
            return rune.ToString();
        }

        return string.Concat(rune.ToString().Select(x => string.Create(CultureInfo.InvariantCulture, $"\\u{(int)x:X4}")));
    }

    private static bool IsParameterName(string name)
        => name.Length > 0 && name.All(x => char.IsAsciiLetterOrDigit(x) || x is '_' or '-');

    private static ArgumentException Invalid(string pattern, string reason)
        => new($"The URL pattern '{pattern}' is not valid: {reason}.", nameof(pattern));
}
