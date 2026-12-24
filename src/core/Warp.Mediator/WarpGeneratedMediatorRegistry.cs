using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Warp.Core.Handlers;

/// <summary>
/// Where the code Warp's source generator emits into an assembly hands over that assembly's handler and pipeline
/// behaviour registrations when its code first runs. <c>AddWarpMediator</c> and <c>AddWarp</c> replay them. Called by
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

    /// <summary>
    /// Leaves the matching registrations out of every later replay onto this service collection. Called by
    /// <c>AddWarp</c> for <c>ExcludeHandlersFromAssembly</c>, not by application code.
    /// </summary>
    public static void Exclude(IServiceCollection services, Func<ServiceDescriptor, bool> excluded)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(excluded);

        services.AddSingleton(new Exclusion(excluded));
    }

    // True on the first replay onto this service collection.
    internal static bool ApplyTo(IServiceCollection services)
    {
        Action<IServiceCollection>[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _registrations];
        }

        var applied = services.LastOrDefault(x => x.ServiceType == typeof(Applied));
        var registered = (applied?.ImplementationInstance as Applied)?.Registrations ?? [];
        var exclusions = services
            .Where(x => x.ServiceType == typeof(Exclusion))
            .Select(x => x.ImplementationInstance)
            .OfType<Exclusion>()
            .ToList();
        foreach (var register in snapshot.Except(registered))
        {
            var start = services.Count;
            register(services);
            RemoveUnwanted(services, start, exclusions);
        }

        if (applied is not null)
        {
            services.Remove(applied);
        }

        services.AddSingleton(new Applied([.. registered.Union(snapshot)]));

        return applied is null;
    }

    // Of what one assembly just registered: excluded handlers, and its generated IMediator, which knows that assembly's
    // handlers only and would take the place of the package's own or of an application's decorator.
    private static void RemoveUnwanted(IServiceCollection services, int start, List<Exclusion> exclusions)
    {
        for (var i = services.Count - 1; i >= start; i--)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType == typeof(IMediator) || exclusions.Exists(x => x.Matches(descriptor)))
            {
                services.RemoveAt(i);
            }
        }
    }

    // What this service collection already holds. AddWarp and AddWarpServer on one host both replay, and an application
    // may call AddWarpMediator as well: a second copy of a behaviour or a message handler would run it twice. Kept in
    // the collection, and replaced rather than changed, so a copied collection carries its own.
    private sealed record Applied(IReadOnlyList<Action<IServiceCollection>> Registrations);

    private sealed record Exclusion(Func<ServiceDescriptor, bool> Matches);
}
