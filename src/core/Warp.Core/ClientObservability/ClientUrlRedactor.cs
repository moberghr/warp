using System.Buffers;
using System.Text;

namespace Warp.Core.ClientObservability;

/// <summary>
/// Replaces the URLs that match a registered pattern with the pattern itself (§8.27), in a value that is a URL
/// and in free text that holds URLs. Built from <see cref="WarpClientObservabilityOptions.RedactUrl"/>; the
/// ingest endpoint applies it before anything is metered, counted or stored. The shipped browser script mirrors
/// this class and <see cref="ClientUrlPath"/>.
/// </summary>
public sealed class ClientUrlRedactor
{
    // What ends a URL inside free text. A browser percent-encodes all of these in a path.
    private static readonly SearchValues<char> Terminators = SearchValues.Create(
        string.Concat(Enumerable.Range(0, 0x21).Select(x => (char)x)) + "\"<>`");

    // Every spelling of a path separator starts with one of these.
    private static readonly SearchValues<char> PathMarks = SearchValues.Create("/%\\");

    private const string Placeholder = "[redacted]";

    private readonly List<ClientUrlRule> _rules = [];

    /// <summary>The registered patterns the longest first: where two of them name the same segment, the name of the first is stored.</summary>
    public IReadOnlyList<ClientUrlRule> Rules => _rules;

    /// <summary>Redacts a value that is one URL or path, relative ones included.</summary>
    public string? RedactUrl(string? value)
    {
        if (!MayMatch(value))
        {
            return value;
        }

        return RedactToken(AsOneToken(value), isUrl: true) ?? value;
    }

    /// <summary>
    /// The redaction of one batch: besides the patterns, it replaces the values that <paramref name="urls"/> (the
    /// URL fields of the batch) hold where a pattern has a parameter, wherever they turn up.
    /// </summary>
    public ClientUrlRedaction ForUrls(IEnumerable<string?> urls)
        => new(this, urls);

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

    internal List<ClientUrlValue> ValuesOf(string? url)
    {
        var values = new List<ClientUrlValue>();
        if (!MayMatch(url))
        {
            return values;
        }

        // Every part, also after a match: /success/K1?next=/success/K2 holds two keys. In a query '&' ends a value.
        var token = AsOneToken(url);
        var text = token[0] is '/' or '\\' ? token : $"/{token}";
        var delimiters = "?#";
        var start = 0;
        while (start < text.Length)
        {
            var length = text.AsSpan(start).IndexOfAny(delimiters);
            var end = length < 0 ? text.Length : start + length;
            RedactPath(text[start..end], values);
            start = end + 1;
            delimiters = "?#&";
        }

        return values;
    }

    internal void Add(string pattern)
    {
        var rule = ClientUrlRule.Parse(pattern);
        if (_rules.Exists(x => string.Equals(x.Template, rule.Template, StringComparison.Ordinal)))
        {
            return;
        }

        var index = _rules.FindIndex(x => x.Segments.Length < rule.Segments.Length);
        _rules.Insert(index < 0 ? _rules.Count : index, rule);
    }

    private bool MayMatch([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? value)
        => _rules.Count > 0 && value is not null && value.AsSpan().ContainsAny(PathMarks);

    // The whole value is the URL, so a character that would end it in free text is part of it here. A browser drops
    // tabs and line breaks from a URL.
    private static string AsOneToken(string value)
        => value.AsSpan().ContainsAny(Terminators)
            ? string.Concat(value.Where(x => x is not ('\t' or '\r' or '\n')).Select(x => Terminators.Contains(x) ? "%20" : x.ToString()))
            : value;

    // Null when no pattern matches, so the caller keeps the original.
    private string? RedactToken(string token, bool isUrl)
    {
        var isRelative = isUrl && token.Length > 0 && token[0] is not ('/' or '\\');
        var url = isRelative ? $"/{token}" : token;

        // Each path in the token on its own: a URL's query can hold another URL. The query string and fragment of a
        // matched URL go too: they often repeat the secret.
        var start = 0;
        while (start < url.Length)
        {
            var length = url.AsSpan(start).IndexOfAny('?', '#');
            var end = length < 0 ? url.Length : start + length;
            if (RedactPath(url[start..end]) is { } path)
            {
                if (ReferenceEquals(path, Placeholder))
                {
                    return Placeholder;
                }

                var redacted = url[..start] + path;

                return isRelative ? redacted[1..] : redacted;
            }

            start = end + 1;
        }

        return null;
    }

    private string? RedactPath(string text, ICollection<ClientUrlValue>? values = null)
    {
        if (!text.AsSpan().ContainsAny(PathMarks))
        {
            return null;
        }

        var path = ClientUrlPath.Parse(text);
        var resolved = path.WithoutDotSegments(resolve: true);

        if (resolved.Redact(_rules, values) is { } redacted)
        {
            return redacted;
        }

        // /success/SECRET/../../orders resolves to a path without the secret, but still shows it. Which of its
        // segments is the secret cannot be said, so the whole URL goes.
        return !ReferenceEquals(resolved, path) && path.WithoutDotSegments(resolve: false).Redact(_rules, values) is not null
            ? Placeholder
            : null;
    }
}
