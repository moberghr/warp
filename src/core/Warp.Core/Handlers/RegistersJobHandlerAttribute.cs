namespace Warp.Core.Handlers;

/// <summary>
/// Marks a generic registration method that makes its type arguments handled at run time without a handler
/// class in the compilation, such as a bridge send (<c>AddBridgeSend&lt;T&gt;</c>, <c>Send&lt;T&gt;()</c>).
/// Warp's source generator reads it: a direct call with a concrete type argument counts that type as handled,
/// so it does not report WARP003 ("job or message type with no handler") for it.
/// </summary>
/// <remarks>
/// The generator sees calls, not what a call does: put the attribute on every public method a user calls,
/// not only on the one that registers. A call through a helper that is itself generic over the type, a
/// registration by reflection, or one in another project is not seen, and WARP003 stays (suppressible) there.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class RegistersJobHandlerAttribute : Attribute
{
    /// <summary>
    /// The type argument is a marker, not a job type: every job type assignable to it is handled (a bridge's
    /// <c>SendAll&lt;TMarker&gt;()</c>). The generator then counts each job contract that implements or derives from it.
    /// </summary>
    public bool ByMarker { get; init; }
}
