using System.Buffers;
using System.Text;

namespace Warp.Core.ClientObservability;

/// <summary>
/// Replaces the URLs that match a registered pattern with the pattern itself (§8.27), in a value that is a URL
/// and in free text that holds URLs. Built from <see cref="WarpClientObservabilityOptions.RedactUrl"/>; the
/// ingest endpoint applies it before anything is metered, counted or stored. The shipped browser script mirrors
/// the token handling below; the matching itself is shared (<see cref="ClientUrlRule.Expression"/>).
/// </summary>
public sealed class ClientUrlRedactor
{
    // What ends a URL inside free text. A browser percent-encodes all of these in a path.
    private static readonly SearchValues<char> Terminators = SearchValues.Create(
        string.Concat(Enumerable.Range(0, 0x21).Select(x => (char)x)) + "\"<>`");

    private static readonly SearchValues<char> PathMarks = SearchValues.Create("/%");

    private readonly List<ClientUrlRule> _rules = [];

    /// <summary>The registered patterns in the order they are applied: the longest first, so a general pattern never hides a more specific one.</summary>
    public IReadOnlyList<ClientUrlRule> Rules => _rules;

    /// <summary>Redacts a value that is one URL or path, relative ones included.</summary>
    public string? RedactUrl(string? value)
    {
        if (!MayMatch(value))
        {
            return value;
        }

        // The whole value is the URL, so a character that would end it in free text is part of it here.
        var url = value.AsSpan().ContainsAny(Terminators)
            ? string.Concat(value.Select(x => Terminators.Contains(x) ? "%20" : x.ToString()))
            : value;

        return RedactToken(url, isUrl: true) ?? value;
    }

    /// <summary>
    /// Redacts every matching URL in free text. The <c>:line:column</c> and the punctuation after a URL are kept,
    /// so a stack frame stays readable. With <paramref name="hasRelativeUrls"/>, a path without a leading slash
    /// matches too, which in prose would hit ordinary words.
    /// </summary>
    public string? RedactText(string? value, bool hasRelativeUrls = false)
    {
        if (!MayMatch(value))
        {
            return value;
        }

        StringBuilder? result = null;
        var copied = 0;
        var position = 0;
        while (position < value.Length)
        {
            var length = value.AsSpan(position).IndexOfAny(Terminators);
            var end = length < 0 ? value.Length : position + length;

            if (value.AsSpan(position, end - position).ContainsAny(PathMarks)
                && RedactToken(value[position..end], hasRelativeUrls) is { } redacted)
            {
                result ??= new StringBuilder(value.Length);
                result.Append(value, copied, position - copied).Append(redacted);
                copied = end;
            }

            position = end + 1;
        }

        return result?.Append(value, copied, value.Length - copied).ToString() ?? value;
    }

    internal void Add(string pattern)
    {
        var rule = ClientUrlRule.Parse(pattern);
        if (_rules.Exists(x => string.Equals(x.Template, rule.Template, StringComparison.Ordinal)))
        {
            return;
        }

        var index = _rules.FindIndex(x => x.SegmentCount < rule.SegmentCount);
        _rules.Insert(index < 0 ? _rules.Count : index, rule);
    }

    private bool MayMatch([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? value)
        => _rules.Count > 0 && value is not null && value.AsSpan().ContainsAny(PathMarks);

    // Null when no pattern matches, so the caller keeps the original.
    private string? RedactToken(string token, bool isUrl)
    {
        var bodyLength = isUrl ? token.Length : LengthWithoutPosition(token);
        var isRelative = isUrl && token[0] != '/';
        var body = isRelative ? "/" + token : token[..bodyLength];
        var isMatch = false;

        foreach (var rule in _rules)
        {
            var match = rule.Regex.Match(body);
            if (!match.Success)
            {
                continue;
            }

            isMatch = true;

            // The query string and fragment of a matched URL go too: they often repeat the secret.
            var query = body.AsSpan(match.Index).IndexOfAny('?', '#');
            if (query >= 0)
            {
                body = body[..(match.Index + query)];
            }

            body = rule.Regex.Replace(body, _ => rule.Template);
        }

        if (!isMatch)
        {
            return null;
        }

        return isRelative ? body[1..] : string.Concat(body, token.AsSpan(bodyLength));
    }

    // Leaves out a trailing ":12:34" (a stack frame's line and column) and closing punctuation.
    private static int LengthWithoutPosition(string token)
    {
        var end = token.Length;
        while (end > 0 && ")]'\\,;:.!".Contains(token[end - 1], StringComparison.Ordinal))
        {
            end--;
        }

        var column = StartOfNumber(token, end);
        var line = column < 0 ? -1 : StartOfNumber(token, column);

        return line < 0 ? end : line;
    }

    // The index of the ':' before the 1 to 7 digits that end at `end`, or -1.
    private static int StartOfNumber(string token, int end)
    {
        var start = end;
        while (start > 0 && end - start < 7 && char.IsAsciiDigit(token[start - 1]))
        {
            start--;
        }

        return start < end && start > 0 && token[start - 1] == ':' ? start - 1 : -1;
    }
}
