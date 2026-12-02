using Amazon.SQS;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.BackgroundServices;

namespace Warp.Bridge.Sqs;

/// <summary>Registers the SQS bridge on a Warp builder.</summary>
public static class SqsBridgeServiceConfiguration
{
    /// <summary>
    /// Sends mapped job types to SQS. The <see cref="IAmazonSQS"/> client comes from DI; when none is
    /// registered the default AWS client (credential chain, region from the environment) is used.
    /// </summary>
    public static IWarpBuilder<TContext> UseSqsBridge<TContext>(this IWarpBuilder<TContext> builder, Action<SqsBridgeBuilder> configure)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        AddBridgeCore(builder);

        var bridge = new SqsBridgeBuilder(builder.Services);
        configure(bridge);
        bridge.Validate();

        var services = builder.Services;
        var registrations = bridge.Registrations.ToList();
        services.AddHostedService(_ => new SqsBridgeStartupCheck(services, registrations));

        return builder;
    }

    /// <summary>
    /// Receives from the SQS queue at <paramref name="queueUrl"/> and turns each message into a Warp job,
    /// de-duplicated through the bridge's inbox table. Runs as a <see cref="WarpBackgroundService"/> on every
    /// server, so register it on <c>AddWarpServer</c>.
    /// </summary>
    public static IWarpBuilder<TContext> AddSqsListener<TContext>(this IWarpBuilder<TContext> builder, string queueUrl, Action<SqsListenerOptions> configure)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(queueUrl);
        ArgumentNullException.ThrowIfNull(configure);

        AddBridgeCore(builder);

        var options = new SqsListenerOptions(queueUrl);
        configure(options);
        options.Validate();

        var name = options.ResolvedName;
        if (builder.Services.Any(x => x.ServiceType == typeof(SqsListenerOptions) && x.ImplementationInstance is SqsListenerOptions other && string.Equals(other.ResolvedName, name, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"An SQS listener named '{name}' is already registered; set a distinct Name.");
        }

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<WarpBackgroundService>(sp => new SqsListenerService<TContext>(
            options,
            sp.GetRequiredService<IAmazonSQS>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<SqsListenerService<TContext>>>()));

        return builder;
    }

    private static void AddBridgeCore(IWarpBuilder builder)
    {
        builder.Services.TryAddSingleton<IAmazonSQS>(_ => new AmazonSQSClient());

        if (builder.Services.Any(x => x.ServiceType == typeof(SqsBridgeMarker)))
        {
            return;
        }

        builder.Services.AddSingleton<SqsBridgeMarker>();
        AddEntityConfigurator(builder.Configuration);

        // EntityConfigurators are read from IOptions<WarpConfiguration> only. When AddWarp ran first, that is
        // AddWarp's configuration, not this (server) builder's, so the inbox would be missing from the model.
        var registered = builder.Services
            .LastOrDefault(x => x.ServiceType == typeof(IOptions<WarpConfiguration>))
            ?.ImplementationInstance as IOptions<WarpConfiguration>;
        if (registered is not null && !ReferenceEquals(registered.Value, builder.Configuration))
        {
            AddEntityConfigurator(registered.Value);
        }
    }

    private static void AddEntityConfigurator(WarpConfiguration configuration) =>
        configuration.EntityConfigurators.Add((modelBuilder, schema) => modelBuilder.ApplySqsBridgeModel(schema));

    private sealed class SqsBridgeMarker;
}
