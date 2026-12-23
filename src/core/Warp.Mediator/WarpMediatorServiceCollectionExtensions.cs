using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;

namespace Warp.Core.Handlers;

public static class WarpMediatorServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IMediator"/> with the request handlers, stream handlers and pipeline behaviours the
    /// source generator found in every loaded assembly. This is all an application that uses only the mediator
    /// needs. <c>AddWarp</c> and <c>AddWarpServer</c> already include it. Calling it again adds only what is new.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Mediator settings, for example <c>x =&gt; x.ScopePerSend = true</c>.</param>
    /// <param name="handlerAssemblies">
    /// Libraries with handlers that the application may not have used yet. .NET loads a referenced assembly on first
    /// use, and until then its handlers are unknown; name one here, for example
    /// <c>typeof(SomeRequest).Assembly</c>, to be sure they are registered.
    /// </param>
    public static IServiceCollection AddWarpMediator(
        this IServiceCollection services,
        Action<WarpMediatorOptions>? configure = null,
        params Assembly[] handlerAssemblies)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (configure is not null)
        {
            var options = new WarpMediatorOptions();
            configure(options);
            services.AddSingleton(options);
        }

        // Runs the generated module initializer, which hands the assembly's registrations over. Once per assembly,
        // however often it is asked.
        foreach (var assembly in handlerAssemblies)
        {
            RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
        }

        WarpGeneratedMediatorRegistry.ApplyTo(services);

        // After the replay: the generated registrations bring a mediator of their own, which knows one assembly's
        // handlers only.
        // Several calls may configure the mediator (AddWarp contributes the options of its merged configuration). Scope
        // per send is off by default, so any call that turned it on decides.
        services.AddScoped<IMediator>(x => x.GetServices<WarpMediatorOptions>().Any(y => y.ScopePerSend)
            ? new ScopePerSendMediator(x, x.GetRequiredService<IServiceScopeFactory>(), x.GetServices<ISendScopeInitializer>())
            : new Mediator(x));

        return services;
    }
}
