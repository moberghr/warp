using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core.BackgroundServices;
using Warp.Core.ErrorGrouping;
using Warp.Core.Events;
using Warp.Core.Handlers;
using Warp.Core.Notifications;

namespace Warp.Core.Bridging;

/// <summary>
/// Registers bridge listeners and sends. A broker package (Warp.Bridge.Aws) calls these with its own kind after
/// registering its <see cref="IBridgeBroker"/> as a keyed service under that kind; applications use the
/// package's own methods.
/// </summary>
public static class BridgeServiceConfiguration
{
    /// <summary>
    /// Receives from <paramref name="options"/>' address through the <paramref name="brokerKind"/> broker and turns
    /// each message into a Warp job, de-duplicated through the inbox (<c>ReceivedMessage</c>). Runs as a
    /// <see cref="WarpBackgroundService"/> on every server, so register it on <c>AddWarpServer</c>.
    /// </summary>
    public static IWarpBuilder<TContext> AddBridgeListener<TContext>(this IWarpBuilder<TContext> builder, string brokerKind, BridgeListenerOptions options)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(brokerKind);
        ArgumentNullException.ThrowIfNull(options);

        options.Validate(options.Name ?? options.Address);

        // A name known now (set, or filled in by the broker package with its default, as AddSqsListener does) must be
        // unique. A default only the broker's Describe can work out is not known yet and is not checked here.
        if (options.Name is { } name)
        {
            Names(builder.Services).Add(name);
        }

        builder.Services.AddSingleton<WarpBackgroundService>(sp => new BridgeListenerService<TContext>(
            options,
            ReceivingBroker(sp, brokerKind, options.Address),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IErrorOccurrenceRecorder>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOptions<WarpConfiguration>>().Value,
            sp.GetRequiredService<ServerTaskSignals<TContext>>(),
            sp.GetRequiredService<IWarpNotificationTransport>(),
            sp.GetRequiredService<ILogger<BridgeListenerService<TContext>>>()));

        // The Listeners page: this listener's identity as this process knows it.
        builder.Services.AddSingleton(sp =>
        {
            var endpoint = sp.GetRequiredKeyedService<IBridgeBroker>(brokerKind).Describe(options.Address);

            var jobTypes = options.Mapper!.JobTypes;

            return new BridgeListenerRegistration(BridgeListenerService<TContext>.ResolveName(options, endpoint), endpoint.Kind, endpoint.Address, options.Queue, jobTypes);
        });

        return builder;
    }

    /// <summary>
    /// Sends every enqueued <typeparamref name="T"/> to <paramref name="address"/> through the
    /// <paramref name="brokerKind"/> broker: the bridge becomes the type's <see cref="IJobHandler{T}"/>, so the job
    /// row is the outbox row and a failed send is an ordinary job failure. A type sent this way cannot also have a
    /// local handler; the host fails at startup if it does. It takes precedence over a
    /// <see cref="AddBridgeSendAll{TMarker}"/> that also matches <typeparamref name="T"/>, in either order.
    /// </summary>
    [RegistersJobHandler]
    public static IWarpBuilder AddBridgeSend<T>(this IWarpBuilder builder, string brokerKind, string address, Action<BridgeSendOptions>? configure = null)
        where T : class, IJob
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(brokerKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(address);

        var services = builder.Services;
        if (Registered(services, typeof(T)) is { } existing)
        {
            if (existing.Marker is null)
            {
                throw new InvalidOperationException($"{typeof(T).Name} is already sent through a bridge; register it once.");
            }

            // An explicit send wins over a marker's: "all to one queue, except these".
            Remove(services, existing);
        }

        var options = new BridgeSendOptions(typeof(T));
        configure?.Invoke(options);
        Register(services, typeof(T), brokerKind, address, options, marker: null);

        return builder;
    }

    /// <summary>
    /// Sends every job type assignable to <typeparamref name="TMarker"/> (the host's own interface or base class)
    /// to <paramref name="address"/>, each as <see cref="AddBridgeSend{T}"/> would with its default type attribute
    /// value (<see cref="BridgeTypeNames.DefaultFor"/>). The types are the job contracts Warp's source generator
    /// recorded for the loaded assemblies (<see cref="WarpGeneratedHandlerRegistry"/>), read now, at registration.
    /// An explicit <see cref="AddBridgeSend{T}"/> of a matched type wins, in either order. Throws when the marker
    /// matches no job type, when a matched type is generic (it has no default wire name: send it explicitly with a
    /// name), or when another marker already sends a matched type.
    /// </summary>
    [RegistersJobHandler(ByMarker = true)]
    public static IWarpBuilder AddBridgeSendAll<TMarker>(this IWarpBuilder builder, string brokerKind, string address, string? typeAttributeName = null, bool carryMetadata = true)
        where TMarker : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(brokerKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(address);

        var matched = MatchedJobTypes(typeof(TMarker), WarpGeneratedHandlerRegistry.JobContracts);
        if (matched.Count == 0)
        {
            throw new InvalidOperationException(
                $"No job type is assignable to {typeof(TMarker).Name}, so SendAll<{typeof(TMarker).Name}>() would send nothing. "
                + "Job types are found among the job contracts of assemblies that reference Warp.SourceGenerator and are loaded when the send is registered.");
        }

        if (matched.FirstOrDefault(x => x.IsGenericTypeDefinition) is { } generic)
        {
            throw new InvalidOperationException(
                $"{generic.Name} matches SendAll<{typeof(TMarker).Name}>() but is generic, so it has no default wire name: send its closed types with Send<T>() and a type name.");
        }

        var services = builder.Services;
        foreach (var jobType in matched)
        {
            if (Registered(services, jobType) is { } existing)
            {
                if (existing.Marker is null)
                {
                    // Sent explicitly already: the explicit send wins.
                    continue;
                }

                throw new InvalidOperationException(
                    $"{jobType.Name} matches both SendAll<{existing.Marker.Name}>() ({existing.Address}) and SendAll<{typeof(TMarker).Name}>() ({address}); "
                    + "send it explicitly with Send<T>() to choose.");
            }

            var options = new BridgeSendOptions(jobType) { CarryMetadata = carryMetadata };
            if (typeAttributeName is not null)
            {
                options.TypeAttributeName = typeAttributeName;
            }

            Register(services, jobType, brokerKind, address, options, typeof(TMarker));
        }

        return builder;
    }

    // Concrete job types implementing or deriving from the marker; generic definitions too, so the caller can name them.
    internal static List<Type> MatchedJobTypes(Type marker, IEnumerable<Type> contracts) =>
        [
            .. contracts
                .Where(x => x.IsGenericTypeDefinition ? DeclaresMarker(x, marker) : marker.IsAssignableFrom(x))
                .OrderBy(x => x.FullName, StringComparer.Ordinal),
        ];

    private static bool DeclaresMarker(Type genericDefinition, Type marker) =>
        genericDefinition.GetInterfaces().Any(x => x == marker)
        || EnumerateBaseTypes(genericDefinition).Any(x => x == marker);

    private static IEnumerable<Type> EnumerateBaseTypes(Type type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            yield return current;
        }
    }

    private static BridgeSendRegistration? Registered(IServiceCollection services, Type jobType) =>
        services
            .Select(x => x.ImplementationInstance)
            .OfType<BridgeSendRegistration>()
            .FirstOrDefault(x => x.JobType == jobType);

    private static void Remove(IServiceCollection services, BridgeSendRegistration registration)
    {
        foreach (var descriptor in registration.Descriptors)
        {
            services.Remove(descriptor);
        }
    }

    private static void Register(IServiceCollection services, Type jobType, string brokerKind, string address, BridgeSendOptions options, Type? marker)
    {
        if (string.IsNullOrWhiteSpace(options.TypeAttributeName))
        {
            throw new InvalidOperationException($"The bridge send of {jobType.Name} needs a type attribute name.");
        }

        if (string.IsNullOrWhiteSpace(options.TypeAttributeValue))
        {
            options.TypeAttributeValue = BridgeTypeNames.Require(jobType, $"the bridge send of {jobType.Name}");
        }

        var registration = new BridgeSendRegistration(jobType, brokerKind, address, options, marker);

        // One delegate instance, kept on the registration: the startup check recognises the bridge's own
        // descriptor by reference. Closed over the job type here, at registration, so resolving it costs no reflection.
        registration.HandlerFactory = (Func<IServiceProvider, object>)typeof(BridgeServiceConfiguration)
            .GetMethod(nameof(HandlerFactory), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(jobType)
            .Invoke(null, [brokerKind, registration])!;

        registration.Descriptors.Add(ServiceDescriptor.Singleton(registration));

        // The Queues page's send counts: recorded in memory by the handler, written in batches by one flusher.
        services.TryAddSingleton<BridgeSendRecorder>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, BridgeSendStatsFlusher>());
        registration.Descriptors.Add(ServiceDescriptor.Singleton(sp =>
        {
            var endpoint = sp.GetRequiredKeyedService<IBridgeBroker>(brokerKind).Describe(address);

            return new BridgeSendEndpoint(jobType, endpoint.Kind, endpoint.Address, endpoint.Name);
        }));
        registration.Descriptors.Add(new ServiceDescriptor(typeof(IJobHandler<>).MakeGenericType(jobType), registration.HandlerFactory, ServiceLifetime.Transient));

        foreach (var descriptor in registration.Descriptors)
        {
            services.Add(descriptor);
        }

        if (!services.Any(x => x.ServiceType == typeof(BridgeStartupCheckMarker)))
        {
            services.AddSingleton<BridgeStartupCheckMarker>();
            services.AddHostedService(_ => new BridgeStartupCheck(services));
        }
    }

    private static BridgeListenerNames Names(IServiceCollection services)
    {
        if (services.LastOrDefault(x => x.ServiceType == typeof(BridgeListenerNames))?.ImplementationInstance is BridgeListenerNames names)
        {
            return names;
        }

        names = new BridgeListenerNames();
        services.AddSingleton(names);

        return names;
    }

    // A send-only broker (SNS) cannot back a listener: fail when the host builds its services, naming the address.
    private static IBridgeBroker ReceivingBroker(IServiceProvider services, string brokerKind, string address)
    {
        var broker = services.GetRequiredKeyedService<IBridgeBroker>(brokerKind);
        if (!broker.CanReceive)
        {
            throw new InvalidOperationException(
                $"The bridge listener for {address} uses the \"{brokerKind}\" broker, which is send-only: nothing can be received from it. "
                + "Listen on a queue subscribed to it instead.");
        }

        return broker;
    }

    private static Func<IServiceProvider, object> HandlerFactory<T>(string brokerKind, BridgeSendRegistration registration)
        where T : class, IJob =>
        sp => new BridgeSendHandler<T>(
            sp.GetRequiredKeyedService<IBridgeBroker>(brokerKind),
            registration,
            sp.GetRequiredService<IJobContext>(),
            sp.GetRequiredService<BridgeSendRecorder>(),
            sp.GetRequiredService<TimeProvider>());

    private sealed class BridgeStartupCheckMarker;
}
