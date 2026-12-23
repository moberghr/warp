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

        var applied = services.LastOrDefault(x => x.ServiceType == typeof(Applied));
        var registered = (applied?.ImplementationInstance as Applied)?.Registrations ?? [];
        foreach (var register in snapshot.Except(registered))
        {
            register(services);
        }

        if (applied is not null)
        {
            services.Remove(applied);
        }

        services.AddSingleton(new Applied([.. registered.Union(snapshot)]));
    }

    // What this service collection already holds. AddWarp and AddWarpServer on one host both replay, and an application
    // may call AddWarpMediator as well: a second copy of a behaviour or a message handler would run it twice. Kept in
    // the collection, and replaced rather than changed, so a copied collection carries its own.
    private sealed record Applied(IReadOnlyList<Action<IServiceCollection>> Registrations);
}
