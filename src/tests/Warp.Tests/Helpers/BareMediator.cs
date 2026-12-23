using Microsoft.Extensions.DependencyInjection;
using Warp.Core.Handlers;

namespace Warp.Tests.Helpers;

/// <summary>
/// The mediator <c>AddWarpMediator</c> registers, without the handlers and behaviours it finds in this assembly, for a
/// test that registers exactly the ones it is about.
/// </summary>
internal static class BareMediator
{
    public static IServiceCollection AddBareMediator(this IServiceCollection services, bool scopePerSend = false)
    {
        var registered = new ServiceCollection();
        registered.AddWarpMediator(x => x.ScopePerSend = scopePerSend);

        // The last IMediator is the package's own; an earlier one is generated from this assembly's handlers.
        services.Add(registered.Last(x => x.ServiceType == typeof(IMediator)));
        services.Add(registered.Last(x => x.ServiceType == typeof(WarpMediatorOptions)));

        return services;
    }
}
