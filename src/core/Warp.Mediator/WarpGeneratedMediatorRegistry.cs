using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Warp.Core.Handlers;

/// <summary>
/// Where the code Warp's source generator emits into an assembly hands over that assembly's handler and pipeline
/// behaviour registrations when the assembly loads. <c>AddWarpMediator</c> and <c>AddWarp</c> replay them. Called by
/// generated code, not by application code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class WarpGeneratedMediatorRegistry
{
    private static readonly Lock _gate = new();
    private static readonly List<Action<IServiceCollection>> _registrations = [];

    public static void Add(Action<IServiceCollection> register)
    {
        ArgumentNullException.ThrowIfNull(register);

        lock (_gate)
        {
            _registrations.Add(register);
        }
    }

    internal static void ApplyTo(IServiceCollection services)
    {
        Action<IServiceCollection>[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _registrations];
        }

        foreach (var register in snapshot)
        {
            register(services);
        }
    }
}
