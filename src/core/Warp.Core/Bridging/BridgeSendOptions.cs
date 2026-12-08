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

    /// <summary>
    /// Sends the job's host metadata (a tenant, say) in the <c>warp-metadata</c> attribute, for a receiving Warp to restore.
    /// Default true; turn it off for a target whose readers are other systems that should not see it.
    /// </summary>
    public bool CarryMetadata { get; set; } = true;
}
