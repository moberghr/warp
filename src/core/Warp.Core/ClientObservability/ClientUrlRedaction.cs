using System.Text;

namespace Warp.Core.ClientObservability;

/// <summary>
/// The redaction of one ingest batch (§8.27), from <see cref="ClientUrlRedactor.ForUrls"/>. It knows the values that
/// the batch's own URLs hold where a pattern has a parameter, and replaces them wherever they turn up: a message
/// often repeats the key alone, or in a spelling no pattern matches. The patterns run after that, as a second net.
/// The shipped browser script mirrors this class.
/// </summary>
public sealed class ClientUrlRedaction
{
    // Shorter values are ordinary text too often ("12", "eur"); they are replaced where a pattern matches only.
    private const int MinValueLength = 6;

    // More distinct values than a real batch holds. Every text of the batch is searched for each of them.
    private const int MaxValues = 200;

    private readonly ClientUrlRedactor _redactor;
    private readonly List<(string Text, string Label)> _values;

    internal ClientUrlRedaction(ClientUrlRedactor redactor, IEnumerable<string?> urls)
    {
        _redactor = redactor;
        _values = redactor.Rules.Count == 0 ? [] : CollectValues(redactor, urls);
    }

    /// <summary>Redacts a value that is one URL or path, relative ones included.</summary>
    public string? RedactUrl(string? value)
        => _redactor.RedactUrl(ReplaceValues(value));

    /// <summary>Redacts free text; see <see cref="ClientUrlRedactor.RedactText"/>.</summary>
    public string? RedactText(string? value, bool hasRelativeUrls = false)
        => _redactor.RedactText(ReplaceValues(value), hasRelativeUrls);

    private static List<(string Text, string Label)> CollectValues(ClientUrlRedactor redactor, IEnumerable<string?> urls)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var url in urls.Distinct(StringComparer.Ordinal))
        {
            foreach (var value in redactor.ValuesOf(url))
            {
                if (found.Count < MaxValues && IsDistinctive(redactor, value))
                {
                    found.TryAdd(value.Text, value.Label);
                }
            }
        }

        // The longest first, so a value that is part of another does not break it up.
        return
        [
            .. found
                .SelectMany(x => SpellingsOf(x.Key).Select(y => (Text: y, Label: x.Value)))
                .DistinctBy(x => x.Text, StringComparer.Ordinal)
                .OrderByDescending(x => x.Text.Length),
        ];
    }

    private static bool IsDistinctive(ClientUrlRedactor redactor, ClientUrlValue value)
    {
        var text = Uri.UnescapeDataString(value.Text);
        if (text.Length < MinValueLength || string.Equals(text, value.Label, StringComparison.Ordinal))
        {
            return false;
        }

        // What a catch-all covers is mostly ordinary words (items, download), and a key nearly always has a digit.
        if (value.IsRest && !text.Any(char.IsAsciiDigit))
        {
            return false;
        }

        // Replacing a pattern's own words would hide the URLs that the pattern is there to find, and one that is
        // part of a parameter's name would be replaced again in the text already redacted.
        return !redactor.Rules
            .SelectMany(x => x.Segments)
            .Any(x => x.Literal.Contains(text, StringComparison.OrdinalIgnoreCase) || x.Text.Contains(text, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> SpellingsOf(string value)
    {
        var decoded = Uri.UnescapeDataString(value);
        var encoded = Uri.EscapeDataString(decoded);

        yield return value;
        yield return decoded;
        yield return encoded;
        yield return WithLowerCaseEscapes(encoded);
    }

    private static string WithLowerCaseEscapes(string encoded)
    {
        var result = new StringBuilder(encoded);
        for (var i = 0; i + 2 < encoded.Length; i++)
        {
            if (encoded[i] == '%')
            {
                result[i + 1] = char.ToLowerInvariant(encoded[i + 1]);
                result[i + 2] = char.ToLowerInvariant(encoded[i + 2]);
            }
        }

        return result.ToString();
    }

    private string? ReplaceValues(string? text)
    {
        if (text is null)
        {
            return null;
        }

        foreach (var (value, label) in _values)
        {
            text = text.Replace(value, label, StringComparison.Ordinal);
        }

        return text;
    }
}
