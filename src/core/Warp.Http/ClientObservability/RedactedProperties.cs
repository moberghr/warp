using System.Globalization;

namespace Warp.Http.ClientObservability;

/// <summary>
/// The properties of one client-sent object under their redacted names (§8.27). Two names can become the same one;
/// the later gets a number, so neither value is lost. The space before it ends a URL, so redacting the name again
/// changes nothing.
/// </summary>
internal sealed class RedactedProperties
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);
    private Dictionary<string, int>? _numbers;

    public IReadOnlyDictionary<string, object?> Values => _values;

    public void Add(string name, object? value)
    {
        if (_values.TryAdd(name, value))
        {
            return;
        }

        // Counted per name: trying every number from 2 again would be quadratic in what a client sends.
        _numbers ??= new Dictionary<string, int>(StringComparer.Ordinal);
        var number = _numbers.GetValueOrDefault(name, 1);
        do
        {
            number++;
        }
        while (!_values.TryAdd(string.Create(CultureInfo.InvariantCulture, $"{name} ({number})"), value));

        _numbers[name] = number;
    }
}
