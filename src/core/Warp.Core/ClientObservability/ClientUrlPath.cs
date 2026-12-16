using System.Buffers;
using System.Globalization;
using System.Text;

namespace Warp.Core.ClientObservability;

/// <summary>
/// One URL path split into segments, and the matching of patterns on it (§8.27). <c>client.js</c> mirrors this
/// class; <c>client-url-cases.json</c> runs through both. All work is linear in the length of the path: it runs on a
/// public endpoint and in a visitor's browser, over text that anyone can choose.
/// </summary>
internal sealed class ClientUrlPath
{
    private static readonly SearchValues<char> Hex = SearchValues.Create("0123456789abcdefABCDEF");

    private readonly string _text;
    private readonly List<Segment> _segments;
    private readonly string _trailing;

    private ClientUrlPath(string text, List<Segment> segments, string trailing)
    {
        _text = text;
        _segments = segments;
        _trailing = trailing;
    }

    /// <summary>
    /// Splits <paramref name="text"/> at every spelling of a separator: '/', the '\' a browser reads as '/', and both
    /// of them percent-encoded at any depth (a URL inside another URL's query) or as \uXXXX (a URL inside JSON text).
    /// </summary>
    public static ClientUrlPath Parse(string text)
    {
        var segments = new List<Segment>();
        var decoded = new StringBuilder();
        var separatorStart = 0;
        var start = 0;
        var isPlain = false;
        var isEscaped = false;
        var position = 0;
        while (position < text.Length)
        {
            var (value, length) = ReadCharacter(text, position);
            if (value is '/' or '\\')
            {
                if (position > start)
                {
                    segments.Add(new Segment(separatorStart, start, position, isPlain, isEscaped ? Uri.UnescapeDataString(decoded.ToString()) : null));
                    separatorStart = position;
                    isPlain = false;
                }

                isPlain |= text[position] == '/';
                start = position + length;
                decoded.Clear();
                isEscaped = false;
            }
            else
            {
                isEscaped |= length > 1;
                AppendDecoded(decoded, text[position], value, length);
            }

            position += length;
        }

        if (text.Length > start)
        {
            segments.Add(new Segment(separatorStart, start, text.Length, isPlain, isEscaped ? Uri.UnescapeDataString(decoded.ToString()) : null));
            separatorStart = text.Length;
        }

        return new ClientUrlPath(text, segments, text[separatorStart..]);
    }

    /// <summary>
    /// The path without its dot segments, or this one when it has none. With <paramref name="resolve"/>, '..' takes
    /// the segment before it along, as it does for the server that answers the URL; without, only the dots go.
    /// </summary>
    public ClientUrlPath WithoutDotSegments(bool resolve)
    {
        if (!_segments.Exists(IsDots))
        {
            return this;
        }

        // The scheme and host of an absolute URL are not path segments.
        var origin = _text[_segments[0].End - 1] == ':' ? 2 : 0;
        var kept = new List<Segment>();
        foreach (var segment in _segments)
        {
            if (!IsDots(segment))
            {
                kept.Add(segment);
            }
            else if (resolve && TextOf(segment).Length == 2 && kept.Count > origin)
            {
                kept.RemoveAt(kept.Count - 1);
            }
        }

        return new ClientUrlPath(_text, kept, _trailing);
    }

    /// <summary>
    /// The path with every match of every rule replaced, or null when none matches. What the parameters stood for is
    /// added to <paramref name="values"/>.
    /// </summary>
    public string? Redact(IReadOnlyList<ClientUrlRule> rules, ICollection<ClientUrlValue>? values = null)
    {
        // Mark for all rules first, on the original segments, and write the text after that: replacing one match at a
        // time would hide the literal that another, overlapping match needs.
        var marks = new ClientUrlMarks(_segments.Count);
        foreach (var rule in rules)
        {
            Mark(rule.Segments, marks);
        }

        if (!marks.Any)
        {
            return null;
        }

        if (values is not null)
        {
            AddValues(marks, values);
        }

        return Render(marks);
    }

    // One character as it is meant: s and %2573 are both 's'.
    private static (char Value, int Length) ReadCharacter(string text, int position)
    {
        var character = text[position];
        if (character == '\\' && position + 1 < text.Length && text[position + 1] is 'u' or 'U' && IsHex(text, position + 2, 4))
        {
            return ((char)ushort.Parse(text.AsSpan(position + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture), 6);
        }

        if (character != '%' || !IsHex(text, position + 1, 2))
        {
            return (character, 1);
        }

        var digits = position + 1;
        while (text[digits] == '2' && text[digits + 1] == '5' && IsHex(text, digits + 2, 2))
        {
            digits += 2;
        }

        return ((char)byte.Parse(text.AsSpan(digits, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture), digits + 2 - position);
    }

    private static bool IsHex(string text, int position, int length)
        => position + length <= text.Length && !text.AsSpan(position, length).ContainsAnyExcept(Hex);

    // A percent-encoded byte stays encoded here: the bytes of one character are only readable together.
    private static void AppendDecoded(StringBuilder decoded, char first, char value, int length)
    {
        if (first == '%' && length > 1)
        {
            decoded.Append('%').Append(((int)value).ToString("X2", CultureInfo.InvariantCulture));

            return;
        }

        decoded.Append(value);
    }

    // The last literal may have more behind it (/orders/SECRET/print' in a message), and the parameter before it
    // must be found all the same.
    private bool IsLiteral(Segment segment, ClientUrlRuleSegment rule, bool isLast = false)
        => isLast
            ? TextOf(segment).StartsWith(rule.Literal, StringComparison.OrdinalIgnoreCase)
            : TextOf(segment).Equals(rule.Literal, StringComparison.OrdinalIgnoreCase);

    private bool IsDots(Segment segment)
        => TextOf(segment) is "." or "..";

    private ReadOnlySpan<char> TextOf(Segment segment)
        => segment.Decoded ?? _text.AsSpan(segment.Start, segment.End - segment.Start);

    // Marks the segments this rule covers, over every place and every way it matches. A cell is (segment, rule
    // segment): first, from the end, which cells lead to a match; then, from the start, which of those are reached.
    private void Mark(ClientUrlRuleSegment[] rule, ClientUrlMarks marks)
    {
        var first = _segments.FindIndex(x => x.Start > x.SeparatorStart && IsLiteral(x, rule[0]));
        if (first < 0)
        {
            return;
        }

        var width = rule.Length;
        var leads = new bool[(_segments.Count - first) * width];
        for (var cell = leads.Length - 1; cell >= 0; cell--)
        {
            leads[cell] = LeadsToMatch(rule, leads, first, cell);
        }

        // Continued: the parameter that took the segment before takes this one too.
        var reached = new bool[leads.Length];
        var continued = new bool[leads.Length];
        for (var cell = 0; cell < leads.Length; cell++)
        {
            var (index, part) = (first + (cell / width), cell % width);
            reached[cell] |= part == 0 && leads[cell];
            if (!reached[cell] && !continued[cell])
            {
                continue;
            }

            var isLastSegment = index == _segments.Count - 1;
            switch (rule[part].Kind)
            {
                case ClientUrlRuleSegmentKind.CatchAll:
                    marks.SetRest(index, rule[part].Text);

                    continue;
                case ClientUrlRuleSegmentKind.Literal:
                    marks.SetLiteral(index, IsLiteral(_segments[index], rule[part]) ? rule[part].Text : null);

                    break;
                default:
                    marks.SetParameter(index, rule[part].Text, isContinued: !reached[cell]);
                    if (isLastSegment && part < width - 1)
                    {
                        marks.SetEmptyRest(rule[part + 1].Text);
                    }

                    // An encoded separator can be part of the value.
                    if (!isLastSegment && !_segments[index + 1].IsPlain)
                    {
                        continued[cell + width] = leads[cell + width];
                    }

                    break;
            }

            if (!isLastSegment && part < width - 1)
            {
                reached[cell + width + 1] = leads[cell + width + 1];
            }
        }
    }

    private bool LeadsToMatch(ClientUrlRuleSegment[] rule, bool[] leads, int first, int cell)
    {
        var width = rule.Length;
        var (index, part) = (first + (cell / width), cell % width);
        var isLastPart = part == width - 1;
        var isLastSegment = index == _segments.Count - 1;
        var leadsOn = !isLastPart && !isLastSegment && leads[cell + width + 1];

        return rule[part].Kind switch
        {
            ClientUrlRuleSegmentKind.CatchAll => true,
            ClientUrlRuleSegmentKind.Literal => (isLastPart || leadsOn) && IsLiteral(_segments[index], rule[part], isLastPart),

            // /orders/{key}/{**rest} also covers /orders/SECRET on its own. Not so after a literal: /share/{**path}
            // needs something to hide.
            _ => isLastPart
                || rule[part + 1].Kind == ClientUrlRuleSegmentKind.CatchAll
                || leadsOn
                || (!isLastSegment && !_segments[index + 1].IsPlain && leads[cell + width]),
        };
    }

    private void AddValues(ClientUrlMarks marks, ICollection<ClientUrlValue> values)
    {
        for (var i = 0; i < _segments.Count; i++)
        {
            if (!marks.IsRest(i) && (marks.IsSwallowed(i) || !marks.IsParameter(i)))
            {
                continue;
            }

            // A catch-all covers separate segments; a parameter with an encoded separator is one value.
            var end = i;
            while (!marks.IsRest(i) && end + 1 < _segments.Count && !marks.IsRest(end + 1) && marks.IsSwallowed(end + 1))
            {
                end++;
            }

            values.Add(new ClientUrlValue(_text[_segments[i].Start.._segments[end].End], marks.LabelOf(i) ?? marks.RestLabel, marks.IsRest(i)));
        }
    }

    private string Render(ClientUrlMarks marks)
    {
        var result = new StringBuilder(_text.Length);
        for (var i = 0; i < _segments.Count; i++)
        {
            if (marks.IsSwallowed(i))
            {
                continue;
            }

            if (marks.LabelOf(i) is { } label)
            {
                result.Append('/').Append(label);

                continue;
            }

            result.Append(_text, _segments[i].SeparatorStart, _segments[i].End - _segments[i].SeparatorStart);
        }

        if (marks.EmptyRest is not null)
        {
            return result.Append('/').Append(marks.EmptyRest).ToString();
        }

        // Only a plain '/' is certain not to be part of the value before it.
        var last = _segments.Count - 1;
        var isPartOfValue = marks.IsSwallowed(last) || marks.IsParameter(last);

        return isPartOfValue && !_trailing.Contains('/', StringComparison.Ordinal)
            ? result.ToString()
            : result.Append(_trailing).ToString();
    }

    private readonly record struct Segment(int SeparatorStart, int Start, int End, bool IsPlain, string? Decoded);
}
