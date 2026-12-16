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

    // Every spelling of a path separator starts with one of these.
    private static readonly SearchValues<char> PathMarks = SearchValues.Create("/%\\");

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
    /// Redacts every matching URL in free text. A URL runs to the next whitespace, double quote, backtick or angle
    /// bracket, so punctuation and a stack frame's line and column right after a redacted segment go with it: they
    /// cannot be told from the end of the secret. With <paramref name="hasRelativeUrls"/>, a path without a leading
    /// slash matches too, which in prose would hit ordinary words.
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
        var isRelative = isUrl && token[0] != '/';
        var url = isRelative ? $"/{token}" : token;
        var resolved = ResolveDotSegments(url);

        // The URL as written too: /success/SECRET/../x resolves to a path without the secret, but still shows it.
        var redacted = Apply(resolved) ?? (ReferenceEquals(resolved, url) ? null : Apply(url));

        return isRelative ? redacted?[1..] : redacted;
    }

    private string? Apply(string url)
    {
        var isMatch = false;
        foreach (var rule in _rules)
        {
            var match = rule.Regex.Match(url);
            if (!match.Success)
            {
                continue;
            }

            isMatch = true;

            // The query string and fragment of a matched URL go too: they often repeat the secret.
            var query = url.AsSpan(match.Index).IndexOfAny('?', '#');
            if (query >= 0)
            {
                url = url[..(match.Index + query)];
            }

            url = rule.Regex.Replace(url, _ => rule.Template);
        }

        return isMatch ? url : null;
    }

    // /success/./SECRET and /success/x/../SECRET are /success/SECRET to the server that answers them. Only a plain
    // '/' needs this: a parameter that starts after an encoded separator takes all that follows.
    private static string ResolveDotSegments(string url)
    {
        if (!url.Contains("/.", StringComparison.Ordinal) && !url.Contains("/%", StringComparison.Ordinal))
        {
            return url;
        }

        var kept = new List<string>();
        var isChanged = false;
        foreach (var segment in url.Split('/'))
        {
            var name = segment.Replace("%2E", ".", StringComparison.OrdinalIgnoreCase).TrimEnd('\\');
            if (name is not ("." or ".."))
            {
                kept.Add(segment);

                continue;
            }

            isChanged = true;
            if (name.Length == 2 && kept.Count > 1)
            {
                kept.RemoveAt(kept.Count - 1);
            }
        }

        return isChanged ? string.Join('/', kept) : url;
    }
}
