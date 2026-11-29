using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Refit;
using Warp.Adapters.Http;
using Warp.Core;

namespace Warp.Adapters.Refit;

/// <summary>
/// Registers Refit interfaces as observed Warp adapters. <c>AddAdapter&lt;TApi&gt;("vendor", a =&gt; ...)</c>
/// wires a named, Refit-backed <see cref="HttpClient"/> onto the standard <c>Warp.Adapters.Http</c>
/// pipeline (<c>WarpAdapterHandler</c> + optional shared rate limit) and names each outbound
/// call after the interface method — existing Refit interfaces, DTOs, auth handlers, and
/// <see cref="RefitSettings"/> (e.g. XML-over-REST serializers) all pass through unchanged.
/// <para>
/// <b>Refit wraps pipeline exceptions.</b> Every exception escaping the <see cref="HttpClient"/> pipeline
/// reaches the caller as <c>ApiRequestException</c> with the real cause on <c>InnerException</c>, so
/// <c>catch (AdapterRateLimitedException)</c> — or a catch of any exception one of your own handlers
/// throws — never fires here. A method returning <c>ApiResponse&lt;T&gt;</c> does not throw at all: the
/// failure lands on the result instead. This is Refit behaviour, not something the
/// <see cref="RefitSettings"/> exception factory can undo (it builds an exception from a
/// <see cref="HttpResponseMessage"/>, and a transport-level throw never produces one).
/// </para>
/// <para>
/// For the shared rate limiter this has two answers: configure
/// <c>UseSharedRateLimit(..., AdapterRateLimitOverflow.Respond429)</c> so a refusal arrives as an
/// ordinary <c>429</c> (with <c>Retry-After</c>) on both Refit shapes, or keep a throwing mode and match
/// with <c>ex.IsAdapterRateLimited()</c> / <c>ex.GetAdapterRetryAfter()</c>, which walk the chain.
/// </para>
/// </summary>
public static class RefitAdapterServiceConfiguration
{
    private const string SupportedRefitVersions = "Refit.HttpClientFactory 11 through 17";

    // Resolved once per process: the Refit registration method this host's Refit.HttpClientFactory provides.
    private static readonly Lazy<MethodInfo?> RefitRegistrationMethod = new(FindRefitRegistrationMethod);

    /// <summary>
    /// Registers the Refit interface <typeparamref name="TApi"/> as an adapter named
    /// <paramref name="name"/> (the adapter's cluster-wide identity). The typed client binds to the
    /// named Warp client, so calls flow through the observing handler and record one call row each,
    /// with the operation set to the interface method name. Configure capture tiers and the shared
    /// rate limit via <paramref name="configure"/>; supply optional Refit behaviour (custom
    /// serializer, auth header getter, exception factory) via <paramref name="refitSettings"/>.
    /// </summary>
    public static IWarpBuilder AddAdapter<TApi>(
        this IWarpBuilder builder,
        string name,
        Action<WarpAdapterHttpOptions> configure,
        RefitSettings? refitSettings = null)
        where TApi : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);

        // Bind the Refit typed client to a Warp client named `name`, then attach the operation-name
        // reader as an additional handler. Registering it here — before the HTTP AddAdapter wires
        // WarpAdapterHandler — makes the reader the outer handler, so the ambient operation scope it
        // pushes from the Refit method name is already active when the Warp handler resolves the name.
        AddRefitClient<TApi>(builder.Services, refitSettings, name)
            .AddHttpMessageHandler(() => new RefitOperationNameReader());

        // Wire the standard observing pipeline (WarpAdapterHandler + shared rate limit) and
        // ensure the Core recording services are present, all on the same named client.
        builder.AddAdapter(name, configure);

        return builder;
    }

    /// <summary>
    /// Registers the Refit typed client <typeparamref name="TApi"/> on the named <see cref="HttpClient"/>,
    /// binding to whichever registration method the host's Refit.HttpClientFactory provides.
    /// <para>
    /// Refit 17 moved <c>AddRefitClient</c> out of Refit.HttpClientFactory (into
    /// Refit.HttpClientFactory.Reflection) and kept only <c>AddRefitGeneratedClient</c>, which takes the
    /// same arguments. A direct call compiled against 11.0.1 (the package minimum) throws
    /// <see cref="MissingMethodException"/> on a Refit 17 host, and one binary cannot bind both methods, so
    /// the method is looked up once by name and invoked through reflection. This runs only at registration,
    /// never on the request path.
    /// </para>
    /// </summary>
    private static IHttpClientBuilder AddRefitClient<TApi>(IServiceCollection services, RefitSettings? refitSettings, string name)
        where TApi : class
    {
        var method = RefitRegistrationMethod.Value
            ?? throw new InvalidOperationException(
                $"The referenced Refit.HttpClientFactory ({typeof(global::Refit.HttpClientFactoryExtensions).Assembly.GetName().Version}) has neither " +
                $"AddRefitClient<T>(IServiceCollection, RefitSettings, string) nor AddRefitGeneratedClient<T>(IServiceCollection, RefitSettings, string). " +
                $"Warp.Adapters.Refit supports {SupportedRefitVersions}.");

        try
        {
            var result = method.MakeGenericMethod(typeof(TApi)).Invoke(null, [services, refitSettings, name]);

            return result as IHttpClientBuilder
                ?? throw new InvalidOperationException($"{method.Name}<{typeof(TApi).Name}> returned no IHttpClientBuilder.");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    /// <summary>
    /// Finds <c>AddRefitClient&lt;T&gt;(IServiceCollection, RefitSettings, string)</c> (Refit 11-16) or, when it
    /// is absent, <c>AddRefitGeneratedClient&lt;T&gt;(IServiceCollection, RefitSettings, string)</c> (Refit 17).
    /// </summary>
    private static MethodInfo? FindRefitRegistrationMethod()
    {
        var methods = typeof(global::Refit.HttpClientFactoryExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static);

        return FindRegistrationMethod(methods, "AddRefitClient") ?? FindRegistrationMethod(methods, "AddRefitGeneratedClient");
    }

    private static MethodInfo? FindRegistrationMethod(MethodInfo[] methods, string methodName)
        => methods.FirstOrDefault(x => string.Equals(x.Name, methodName, StringComparison.Ordinal) && x.IsGenericMethodDefinition && x.GetGenericArguments().Length == 1 && HasRegistrationParameters(x));

    private static bool HasRegistrationParameters(MethodInfo method)
    {
        var parameters = method.GetParameters();

        return parameters.Length == 3
            && parameters[0].ParameterType == typeof(IServiceCollection)
            && parameters[1].ParameterType == typeof(RefitSettings)
            && parameters[2].ParameterType == typeof(string)
            && typeof(IHttpClientBuilder).IsAssignableFrom(method.ReturnType);
    }
}
