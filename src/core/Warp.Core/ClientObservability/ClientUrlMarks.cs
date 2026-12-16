namespace Warp.Core.ClientObservability;

/// <summary>What the patterns that match a <see cref="ClientUrlPath"/> say about each of its segments (§8.27).</summary>
internal sealed class ClientUrlMarks(int count)
{
    private readonly string?[] _labels = new string?[count];
    private readonly bool[] _parameters = new bool[count];
    private readonly bool[] _continued = new bool[count];
    private int _rest = int.MaxValue;
    private string? _emptyRest;

    public bool Any { get; private set; }

    /// <summary>The catch-all of a match that had nothing left for it; none when another one took the last segment.</summary>
    public string? EmptyRest => _rest == int.MaxValue ? _emptyRest : null;

    public string? LabelOf(int index) => _labels[index];

    public string RestLabel => _labels[_rest] ?? string.Empty;

    public bool IsParameter(int index) => _parameters[index];

    public bool IsRest(int index) => index >= _rest;

    /// <summary>Part of a value that an earlier segment's label already stands for.</summary>
    public bool IsSwallowed(int index) => index > _rest || (_continued[index] && index != _rest);

    public void SetLiteral(int index, string? label)
    {
        Any = true;
        _labels[index] ??= label;
    }

    // Wins over a literal: what one match reads as a name can be the secret of another.
    public void SetParameter(int index, string label, bool isContinued)
    {
        Any = true;
        _labels[index] = _parameters[index] ? _labels[index] : label;
        _parameters[index] = true;
        _continued[index] |= isContinued;
    }

    public void SetRest(int index, string label)
    {
        Any = true;
        _parameters[index] = true;
        if (index < _rest)
        {
            _rest = index;
            _labels[index] = label;
        }
    }

    public void SetEmptyRest(string label)
        => _emptyRest ??= label;
}
