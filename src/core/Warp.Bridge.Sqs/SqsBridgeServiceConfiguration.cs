using Amazon.SQS;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.Bridging;

namespace Warp.Bridge.Sqs;

/// <summary>Registers the SQS bridge on a Warp builder.</summary>
public static class SqsBridgeServiceConfiguration
{
    /// <summary>
    /// Sends mapped job types to SQS. The <see cref="IAmazonSQS"/> client comes from DI; when none is registered
    /// the default AWS client (credential chain, region from the environment) is used.
    /// </summary>
    public static IWarpBuilder<TContext> UseSqsBridge<TContext>(this IWarpBuilder<TContext> builder, Action<SqsBridgeBuilder> configure)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        AddBroker(builder.Services);

        var bridge = new SqsBridgeBuilder();
        configure(bridge);
        bridge.Apply(builder);

        return builder;
    }

    /// <summary>
    /// Receives from the SQS queue at <paramref name="queueUrl"/> and turns each message into a Warp job,
    /// de-duplicated through Warp's inbox (<c>ReceivedMessage</c>). Runs as a <see cref="WarpBackgroundService"/> on
    /// every server, so register it on <c>AddWarpServer</c>.
    /// </summary>
    public static IWarpBuilder<TContext> AddSqsListener<TContext>(this IWarpBuilder<TContext> builder, string queueUrl, Action<SqsListenerOptions> configure)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(queueUrl);
        ArgumentNullException.ThrowIfNull(configure);

        var settings = AddBroker(builder.Services);

        var options = new SqsListenerOptions(queueUrl);
        configure(options);
        options.ValidateSqs();
        settings.Set(queueUrl, options.WaitTimeSeconds);

        return builder.AddBridgeListener(SqsBridgeBroker.Kind, options);
    }

    private static SqsReceiveSettings AddBroker(IServiceCollection services)
    {
        services.TryAddSingleton<IAmazonSQS>(_ => new AmazonSQSClient());

        if (services.LastOrDefault(x => x.ServiceType == typeof(SqsReceiveSettings))?.ImplementationInstance is SqsReceiveSettings existing)
        {
            return existing;
        }

        var settings = new SqsReceiveSettings();
        services.AddSingleton(settings);
        services.AddKeyedSingleton<IBridgeBroker>(SqsBridgeBroker.Kind, (sp, _) => new SqsBridgeBroker(sp.GetRequiredService<IAmazonSQS>(), settings));

        return settings;
    }
}
