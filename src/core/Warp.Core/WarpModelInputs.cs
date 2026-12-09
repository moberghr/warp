namespace Warp.Core;

// What a Warp model is built from: the schema, the external entity configurators (delegate equality: the same
// method on the same target, so a non-capturing addon lambda is equal across hosts) and the resolved names.
internal sealed class WarpModelInputs : IEquatable<WarpModelInputs>
{
    private readonly Delegate[] _configurators;
    private readonly object? _names;

    public WarpModelInputs(string? schema, Delegate[] configurators, object? names)
    {
        Schema = schema;
        _configurators = configurators;
        _names = names;
    }

    public string? Schema { get; }

    public bool Equals(WarpModelInputs? other)
    {
        return other != null
            && string.Equals(Schema, other.Schema, StringComparison.Ordinal)
            && _configurators.SequenceEqual(other._configurators)
            && Equals(_names, other._names);
    }

    public override bool Equals(object? obj) => Equals(obj as WarpModelInputs);

    public override int GetHashCode() => HashCode.Combine(Schema, _configurators.Length, _names);
}
