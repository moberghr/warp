using Amazon.SimpleNotificationService;
using Amazon.SQS;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.Bridging;

namespace Warp.Bridge.Aws;

/// <summary>Registers the AWS bridge (SQS queues, SNS topics) on a Warp builder.</summary>
public static class AwsBridgeServiceConfiguration
{
    /// <summary>
    /// Sends mapped job types to SQS queues and SNS topics. The <see cref="IAmazonSQS"/> and
    /// <see cref="IAmazonSimpleNotificationService"/> clients come from DI; when one is not registered the default AWS
    /// client (credential chain, region from the environment) is used.
    /// </summary>
    public static IWarpBuilder<TContext> UseAwsBridge<TContext>(this IWarpBuilder<TContext> builder, Action<AwsBridgeBuilder> configure)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        AddBroker(builder.Services);

        var bridge = new AwsBridgeBuilder();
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

        if (SnsBridgeBroker.IsTopicArn(queueUrl))
        {
            throw new ArgumentException(
                $"{queueUrl} is an SNS topic ARN, which cannot be received from: subscribe an SQS queue to the topic and listen on the queue's URL "
                + "(with SqsMappers.Sns as the mapper unless the subscription uses raw message delivery).",
                nameof(queueUrl));
        }

        var settings = AddBroker(builder.Services);

        var options = new SqsListenerOptions(queueUrl);
        configure(options);
        options.ValidateSqs();

        // The broker's default name, set now so two queues that end in the same name are refused at registration.
        options.Name ??= $"{SqsBridgeBroker.Kind}:{queueUrl[(queueUrl.LastIndexOf('/') + 1)..]}";
        settings.Set(queueUrl, options.WaitTimeSeconds);

        return builder.AddBridgeListener(SqsBridgeBroker.Kind, options);
    }

    private static SqsReceiveSettings AddBroker(IServiceCollection services)
    {
        services.TryAddSingleton<IAmazonSQS>(_ => new AmazonSQSClient());
        services.TryAddSingleton<IAmazonSimpleNotificationService>(_ => new AmazonSimpleNotificationServiceClient());

        if (services.LastOrDefault(x => x.ServiceType == typeof(SqsReceiveSettings))?.ImplementationInstance is SqsReceiveSettings existing)
        {
            return existing;
        }

        var settings = new SqsReceiveSettings();
        services.AddSingleton(settings);
        services.AddKeyedSingleton<IBridgeBroker>(SqsBridgeBroker.Kind, (sp, _) => new SqsBridgeBroker(sp.GetRequiredService<IAmazonSQS>(), settings));
        services.AddKeyedSingleton<IBridgeBroker>(SnsBridgeBroker.Kind, (sp, _) => new SnsBridgeBroker(sp.GetRequiredService<IAmazonSimpleNotificationService>()));

        return settings;
    }
}
