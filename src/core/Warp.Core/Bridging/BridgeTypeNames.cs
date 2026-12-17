namespace Warp.Core.Bridging;

/// <summary>
/// The default wire name of a job type, shared by the send side (<see cref="BridgeSendOptions"/>) and the receive side
/// (<see cref="BridgeTypeAttributeMapper.Map{T}()"/>, <see cref="BridgeMappers.OneType{T}"/>), so the two cannot drift.
/// </summary>
internal static class BridgeTypeNames
{
    /// <summary>
    /// The type's simple name (<c>Shop.Orders.OrderPlaced</c> ⇒ <c>OrderPlaced</c>). A generic type has no default: its
    /// CLR name (<c>Envelope`1</c>) is a .NET detail a non-.NET peer should not have to match, so it needs an explicit
    /// name on both sides.
    /// </summary>
    /// <returns>The default wire name, or null for a generic type.</returns>
    public static string? DefaultFor(Type jobType)
    {
        ArgumentNullException.ThrowIfNull(jobType);

        return jobType.IsGenericType ? null : jobType.Name;
    }

    internal static string Require(Type jobType, string where) =>
        DefaultFor(jobType)
        ?? throw new InvalidOperationException(
            $"{jobType.Name} is generic, so it has no default wire name: {where} needs an explicit type name.");
}
