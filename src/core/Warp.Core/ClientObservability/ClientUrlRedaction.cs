using System.Buffers;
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
    private const int MinLength = 6;

    // Without a digit, only something this long is taken for a key instead of a word.
    private const int MinLengthWithoutDigit = 20;

    // A URL with hundreds of segments must not push out the key that another URL brought.
    private const int MaxValuesPerUrl = 8;
    private const int MaxValues = 200;

    private readonly ClientUrlRedactor _redactor;

    // By decoded value; Raw is as the URL spells it.
    private readonly Dictionary<string, (string Raw, string Label)> _values = [];

    // Every spelling of every value, and by the first characters how long the ones are that start so, the longest
    // first. Looked up by length, so many values that start the same cost no more than a few.
    private readonly Dictionary<string, string> _spellings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int[]> _lengths = new(StringComparer.Ordinal);
    private readonly SearchValues<string>? _search;

    internal ClientUrlRedaction(ClientUrlRedactor redactor, IEnumerable<string?> urls)
    {
        _redactor = redactor;
        if (redactor.Rules.Count == 0)
        {
            return;
        }

        _values = CollectValues(redactor, urls);
        if (_values.Count == 0)
        {
            return;
        }

        var spellings = _values
            .SelectMany(x => SpellingsOf(x.Key).Append(x.Value.Raw).Select(y => (Text: y, x.Value.Label)))
            .DistinctBy(x => x.Text, StringComparer.Ordinal);
        foreach (var (text, label) in spellings)
        {
            _spellings.Add(text, label);
        }

        foreach (var group in _spellings.Keys.GroupBy(x => x[..MinLength], StringComparer.Ordinal))
        {
            _lengths.Add(group.Key, [.. group.Select(x => x.Length).Distinct().OrderDescending()]);
        }

        _search = SearchValues.Create([.. _spellings.Keys], StringComparison.Ordinal);
    }

    /// <summary>Redacts a value that is one URL or path, relative ones included.</summary>
    public string? RedactUrl(string? value)
        => _redactor.RedactUrl(ReplaceValues(value));

    /// <summary>Redacts free text; see <see cref="ClientUrlRedactor.RedactText"/>.</summary>
    public string? RedactText(string? value, bool hasRelativeUrls = false)
        => _redactor.RedactText(ReplaceValues(value), hasRelativeUrls);

    /// <summary>The parameter that <paramref name="value"/> as a whole stands for, or null. For a number, which has no text to replace in.</summary>
    public string? LabelOf(string value)
        => _values.TryGetValue(value, out var found) ? found.Label : null;

    // Over the limit the values seen last are kept, as in the script.
    private static Dictionary<string, (string Raw, string Label)> CollectValues(ClientUrlRedactor redactor, IEnumerable<string?> urls)
    {
        var found = new Dictionary<string, (string Raw, string Label, int Order)>(StringComparer.Ordinal);
        var order = 0;
        foreach (var url in urls)
        {
            var values = redactor.ValuesOf(url)
                .Select(x => (Text: Uri.UnescapeDataString(x.Text), Raw: x.Text, x.Label))
                .Where(x => IsIdentifier(redactor, x.Text))
                .Take(MaxValuesPerUrl);

            foreach (var (text, raw, label) in values)
            {
                found[text] = (raw, label, order++);
            }
        }

        return found
            .OrderByDescending(x => x.Value.Order)
            .Take(MaxValues)
            .ToDictionary(x => x.Key, x => (x.Value.Raw, x.Value.Label), StringComparer.Ordinal);
    }

    // THE rule: it looks like an identifier or a key, not like a word ("request", "create"), which other text uses too.
    private static bool IsIdentifier(ClientUrlRedactor redactor, string text)
    {
        if (text.Length < MinLength || (text.Length < MinLengthWithoutDigit && !text.Any(char.IsAsciiDigit)))
        {
            return false;
        }

        // Not a word of a pattern itself (/oauth2/{token}): replacing it would hide the URLs the pattern is there to
        // find, and one inside a parameter's name would be replaced again in text that is already redacted.
        return !redactor.Rules
            .SelectMany(x => x.Segments)
            .Any(x => x.Literal.Contains(text, StringComparison.OrdinalIgnoreCase) || x.Text.Contains(text, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> SpellingsOf(string value)
    {
        var encoded = Uri.EscapeDataString(value);

        yield return value;
        yield return encoded;
        yield return WithLowerCaseEscapes(encoded);

        // As encodeURIComponent writes it.
        yield return encoded
            .Replace("%21", "!", StringComparison.Ordinal)
            .Replace("%27", "'", StringComparison.Ordinal)
            .Replace("%28", "(", StringComparison.Ordinal)
            .Replace("%29", ")", StringComparison.Ordinal)
            .Replace("%2A", "*", StringComparison.Ordinal);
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

    // One pass, however many values there are.
    private string? ReplaceValues(string? text)
    {
        if (text is null || _search is null)
        {
            return text;
        }

        var start = NextFrom(text, 0);
        if (start < 0)
        {
            return text;
        }

        var result = new StringBuilder(text.Length);
        var copied = 0;
        while (start >= 0)
        {
            var end = start + LongestAt(text, start, out var label);

            // Values that overlap go together, or the end of the second one would stay.
            var next = NextFrom(text, start + 1);
            while (next >= 0 && next < end)
            {
                end = Math.Max(end, next + LongestAt(text, next, out _));
                next = NextFrom(text, next + 1);
            }

            result.Append(text, copied, start - copied).Append(label);
            copied = end;
            start = next;
        }

        return result.Append(text, copied, text.Length - copied).ToString();
    }

    private int NextFrom(string text, int index)
    {
        var next = text.AsSpan(index).IndexOfAny(_search!);

        return next < 0 ? next : index + next;
    }

    // The length of the longest value at a place where one is known to be.
    private int LongestAt(string text, int index, out string label)
    {
        var spellings = _spellings.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var length in _lengths.GetAlternateLookup<ReadOnlySpan<char>>()[text.AsSpan(index, MinLength)])
        {
            if (length <= text.Length - index && spellings.TryGetValue(text.AsSpan(index, length), out var found))
            {
                label = found;

                return length;
            }
        }

        throw new InvalidOperationException("The search found a value that is not one of the spellings.");
    }
}
