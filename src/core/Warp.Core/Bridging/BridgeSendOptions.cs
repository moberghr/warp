namespace Warp.Core.Bridging;

/// <summary>How one job type is sent through a broker.</summary>
public sealed class BridgeSendOptions
{
    internal BridgeSendOptions(Type jobType)
    {
        TypeAttributeValue = BridgeTypeNames.DefaultFor(jobType);
    }

    /// <summary>The attribute that carries the type. Default <c>Type</c>.</summary>
    public string TypeAttributeName { get; set; } = BridgeAttributeNames.DefaultType;

    /// <summary>
    /// The type attribute's value. Default: <see cref="BridgeTypeNames.DefaultFor"/> (the type's simple name; none for a
    /// generic type, which must name itself).
    /// </summary>
    public string? TypeAttributeValue { get; set; }
}
