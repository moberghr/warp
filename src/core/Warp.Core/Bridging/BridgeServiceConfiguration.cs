using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core.BackgroundServices;
using Warp.Core.ErrorGrouping;
using Warp.Core.Handlers;

namespace Warp.Core.Bridging;

/// <summary>
/// Registers bridge listeners and sends. A broker package (Warp.Bridge.Sqs) calls these with its own kind after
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

        builder.Services.AddSingleton<WarpBackgroundService>(sp => new BridgeListenerService<TContext>(
            options,
            sp.GetRequiredKeyedService<IBridgeBroker>(brokerKind),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IErrorOccurrenceRecorder>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOptions<WarpConfiguration>>().Value,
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
    /// local handler; the host fails at startup if it does.
    /// </summary>
    [RegistersJobHandler]
    public static IWarpBuilder AddBridgeSend<T>(this IWarpBuilder builder, string brokerKind, string address, Action<BridgeSendOptions>? configure = null)
        where T : class, IJob
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(brokerKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(address);

        var services = builder.Services;
        if (services.Any(x => x.ImplementationInstance is BridgeSendRegistration existing && existing.JobType == typeof(T)))
        {
            throw new InvalidOperationException($"{typeof(T).Name} is already sent through a bridge; register it once.");
        }

        var options = new BridgeSendOptions(typeof(T));
        configure?.Invoke(options);
        if (string.IsNullOrWhiteSpace(options.TypeAttributeName))
        {
            throw new InvalidOperationException($"The bridge send of {typeof(T).Name} needs a type attribute name.");
        }

        if (string.IsNullOrWhiteSpace(options.TypeAttributeValue))
        {
            options.TypeAttributeValue = BridgeTypeNames.Require(typeof(T), $"the bridge send of {typeof(T).Name}");
        }

        var registration = new BridgeSendRegistration(typeof(T), brokerKind, address, options);

        // One delegate instance, kept on the registration: the startup check recognises the bridge's own
        // descriptor by reference.
        registration.HandlerFactory = CreateHandler;

        services.AddSingleton(registration);

        // The Queues page's send counts: recorded in memory by the handler, written in batches by one flusher.
        services.TryAddSingleton<BridgeSendRecorder>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, BridgeSendStatsFlusher>());
        services.AddSingleton(sp =>
        {
            var endpoint = sp.GetRequiredKeyedService<IBridgeBroker>(brokerKind).Describe(address);

            return new BridgeSendEndpoint(typeof(T), endpoint.Kind, endpoint.Address, endpoint.Name);
        });
        services.Add(new ServiceDescriptor(typeof(IJobHandler<T>), registration.HandlerFactory, ServiceLifetime.Transient));

        if (!services.Any(x => x.ServiceType == typeof(BridgeStartupCheckMarker)))
        {
            services.AddSingleton<BridgeStartupCheckMarker>();
            services.AddHostedService(_ => new BridgeStartupCheck(services));
        }

        return builder;

        object CreateHandler(IServiceProvider sp) =>
            new BridgeSendHandler<T>(
                sp.GetRequiredKeyedService<IBridgeBroker>(brokerKind),
                registration,
                sp.GetRequiredService<IJobContext>(),
                sp.GetRequiredService<BridgeSendRecorder>(),
                sp.GetRequiredService<TimeProvider>());
    }

    private sealed class BridgeStartupCheckMarker;
}
