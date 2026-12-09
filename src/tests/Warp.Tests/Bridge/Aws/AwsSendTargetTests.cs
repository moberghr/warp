using Amazon.SimpleNotificationService;
using Amazon.SQS;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Warp.Bridge.Aws;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.Bridging;
using Warp.Tests.Bridging;

namespace Warp.Tests.Bridge.Aws;

// Where UseAwsBridge sends: a queue (ToQueue) or a topic (ToTopic), and the shapes refused at registration.
[Trait("Category", "NoDb")]
public class AwsSendTargetTests
{
    private const string QueueUrl = "https://sqs.eu-west-1.amazonaws.com/000000000000/orders";
    private const string TopicArn = "arn:aws:sns:eu-west-1:000000000000:order-events";

    [TimedFact]
    public void ToTopic_Send_RegistersTheTopicAsAnSnsSendTarget()
    {
        using var provider = Provider(opt => opt.UseAwsBridge(x => x.Send<BridgeOutboundCommand>().ToTopic(TopicArn)));

        var endpoint = provider.GetServices<BridgeSendEndpoint>().ShouldHaveSingleItem();
        endpoint.Kind.ShouldBe("sns");
        endpoint.Address.ShouldBe(TopicArn);
        endpoint.Name.ShouldBe("order-events");
    }

    [TimedFact]
    public void ToTopic_SendAll_SendsEveryMatchedTypeToTheTopic()
    {
        using var provider = Provider(opt => opt.UseAwsBridge(x => x.SendAll<IBridgeTestEvent>().ToTopic(TopicArn)));

        var endpoints = provider.GetServices<BridgeSendEndpoint>().ToList();
        endpoints.Select(x => x.JobType).ShouldBe([typeof(BridgeOrderEvent), typeof(BridgeRefundEvent)], ignoreOrder: true);
        endpoints.ShouldAllBe(x => x.Kind == "sns" && x.Address == TopicArn);
    }

    [TimedFact]
    public void ToTopic_FifoTopic_Throws()
    {
        var ex = Should.Throw<ArgumentException>(() => Provider(opt => opt.UseAwsBridge(x => x.Send<BridgeOutboundCommand>().ToTopic(TopicArn + ".fifo"))));

        ex.Message.ShouldContain("FIFO");
    }

    [TimedFact]
    public void ToQueue_FifoQueue_Throws()
    {
        var ex = Should.Throw<ArgumentException>(() => Provider(opt => opt.UseAwsBridge(x => x.Send<BridgeOutboundCommand>().ToQueue(QueueUrl + ".fifo"))));

        ex.Message.ShouldContain("FIFO");
    }

    [TimedFact]
    public void SendAllToQueue_FifoQueue_Throws()
    {
        var ex = Should.Throw<ArgumentException>(() => Provider(opt => opt.UseAwsBridge(x => x.SendAll<IBridgeTestEvent>().ToQueue(QueueUrl + ".fifo"))));

        ex.Message.ShouldContain("FIFO");
    }

    [TimedFact]
    public void ToTopic_QueueUrl_Throws()
    {
        var ex = Should.Throw<ArgumentException>(() => Provider(opt => opt.UseAwsBridge(x => x.Send<BridgeOutboundCommand>().ToTopic(QueueUrl))));

        ex.Message.ShouldContain("not an SNS topic ARN");
    }

    [TimedFact]
    public void ToQueue_TopicArn_Throws()
    {
        var ex = Should.Throw<ArgumentException>(() => Provider(opt => opt.UseAwsBridge(x => x.Send<BridgeOutboundCommand>().ToQueue(TopicArn))));

        ex.Message.ShouldContain("ToTopic");
    }

    [TimedFact]
    public void ToQueueThenToTopic_Throws()
    {
        var ex = Should.Throw<InvalidOperationException>(() => Provider(opt => opt.UseAwsBridge(x => x.Send<BridgeOutboundCommand>().ToQueue(QueueUrl).ToTopic(TopicArn))));

        ex.Message.ShouldContain("one target");
    }

    [TimedFact]
    public void Send_NoTarget_ThrowsNamingBothTargets()
    {
        var ex = Should.Throw<InvalidOperationException>(() => Provider(opt => opt.UseAwsBridge(x => x.Send<BridgeOutboundCommand>())));

        ex.Message.ShouldContain("ToQueue(url) or ToTopic(arn)");
    }

    [TimedFact]
    public void AddSqsListener_TopicArn_Throws()
    {
        var ex = Should.Throw<ArgumentException>(() => Provider(opt => opt.AddSqsListener(TopicArn, x => x.Mapper = BridgeMappers.OneType<BridgePurchaseEvent>())));

        ex.Message.ShouldContain("cannot be received from");
    }

    [TimedFact]
    public void AddBridgeListener_SnsKind_FailsWhenTheListenerIsBuilt()
    {
        using var provider = Provider(opt =>
        {
            opt.UseAwsBridge(x => x.Send<BridgeOutboundCommand>().ToTopic(TopicArn));
            opt.AddBridgeListener("sns", new BridgeListenerOptions(TopicArn) { Mapper = BridgeMappers.OneType<BridgePurchaseEvent>() });
        });

        var ex = Should.Throw<InvalidOperationException>(() => provider.GetServices<WarpBackgroundService>().ToList());

        ex.Message.ShouldContain("send-only");
    }

    [TimedTheory]
    [InlineData(0)]
    [InlineData(21)]
    public void AddSqsListener_WaitTimeOutsideOneToTwenty_Throws(int seconds)
    {
        var ex = Should.Throw<InvalidOperationException>(() => Provider(opt => opt.AddSqsListener(QueueUrl, x =>
        {
            x.Mapper = BridgeMappers.OneType<BridgePurchaseEvent>();
            x.WaitTimeSeconds = seconds;
        })));

        ex.Message.ShouldContain("WaitTimeSeconds must be 1–20");
    }

    [TimedTheory]
    [InlineData(0)]
    [InlineData(11)]
    public void AddSqsListener_MessagesPerReceiveOutsideOneToTen_Throws(int maxMessages)
    {
        var ex = Should.Throw<InvalidOperationException>(() => Provider(opt => opt.AddSqsListener(QueueUrl, x =>
        {
            x.Mapper = BridgeMappers.OneType<BridgePurchaseEvent>();
            x.MaxMessages = maxMessages;
        })));

        ex.Message.ShouldContain("MaxMessages must be 1–10");
    }

    [TimedFact]
    public void AddSqsListener_TwoQueuesWithOneName_ThrowsAndAsksForAName()
    {
        var ex = Should.Throw<InvalidOperationException>(() => Provider(opt => opt
            .AddSqsListener("https://sqs.eu-west-1.amazonaws.com/111111111111/orders", x => x.Mapper = BridgeMappers.OneType<BridgePurchaseEvent>())
            .AddSqsListener("https://sqs.eu-west-1.amazonaws.com/222222222222/orders", x => x.Mapper = BridgeMappers.OneType<BridgePurchaseEvent>())));

        ex.Message.ShouldContain("sqs:orders");
        ex.Message.ShouldContain("set Name");
    }

    [TimedFact]
    public void AddSqsListener_TwoQueuesWithOneNameButDistinctNames_Registers()
    {
        using var provider = Provider(opt => opt
            .AddSqsListener("https://sqs.eu-west-1.amazonaws.com/111111111111/orders", x =>
            {
                x.Name = "sqs:orders-eu";
                x.Mapper = BridgeMappers.OneType<BridgePurchaseEvent>();
            })
            .AddSqsListener("https://sqs.eu-west-1.amazonaws.com/222222222222/orders", x => x.Mapper = BridgeMappers.OneType<BridgePurchaseEvent>()));

        provider.GetServices<BridgeListenerRegistration>().Select(x => x.Name).ShouldBe(["sqs:orders-eu", "sqs:orders"], ignoreOrder: true);
    }

    [TimedFact]
    public void WithoutMetadata_SendAndSendAll_TurnTheMetadataAttributeOff()
    {
        using var provider = Provider(opt => opt.UseAwsBridge(x =>
        {
            x.Send<BridgeOutboundCommand>().ToQueue(QueueUrl).WithoutMetadata();
            x.SendAll<IBridgeTestEvent>().ToTopic(TopicArn).WithoutMetadata();
        }));

        var registrations = provider.GetServices<BridgeSendRegistration>().ToList();

        registrations.Count.ShouldBe(3);
        registrations.ShouldAllBe(x => !x.Options.CarryMetadata);
    }

    [TimedFact]
    public void SendAll_TypeAttribute_NamesTheAttributeEveryMatchedTypeIsSentUnder()
    {
        using var provider = Provider(opt => opt.UseAwsBridge(x => x.SendAll<IBridgeTestEvent>().ToQueue(QueueUrl).TypeAttribute("MessageType")));

        var registrations = provider.GetServices<BridgeSendRegistration>().ToList();

        registrations.ShouldNotBeEmpty();
        registrations.ShouldAllBe(x => x.Options.TypeAttributeName == "MessageType" && x.Options.CarryMetadata);
    }

    [TimedFact]
    public async Task AddSqsListener_TwoQueues_EachReceivesWithItsOwnWaitTime()
    {
        const string other = "https://sqs.eu-west-1.amazonaws.com/000000000000/payments";
        var sqs = new Mock<IAmazonSQS>();
        sqs.Setup(x => x.ReceiveMessageAsync(It.IsAny<Amazon.SQS.Model.ReceiveMessageRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Amazon.SQS.Model.ReceiveMessageResponse());
        var services = new ServiceCollection();
        services.AddDbContext<AwsTargetContext>(x => x.UseInMemoryDatabase("aws-waits"));
        services.AddSingleton(sqs.Object);
        services.AddWarp<AwsTargetContext>(opt => opt
            .AddSqsListener(QueueUrl, x =>
            {
                x.Mapper = BridgeMappers.OneType<BridgePurchaseEvent>();
                x.WaitTimeSeconds = 3;
            })
            .AddSqsListener(other, x =>
            {
                x.Mapper = BridgeMappers.OneType<BridgePurchaseEvent>();
                x.WaitTimeSeconds = 17;
            }));
        await using var provider = services.BuildServiceProvider();
        var broker = provider.GetRequiredKeyedService<IBridgeBroker>("sqs");

        await broker.ReceiveAsync(QueueUrl, 10, CancellationToken.None);
        await broker.ReceiveAsync(other, 10, CancellationToken.None);

        sqs.Verify(x => x.ReceiveMessageAsync(It.Is<Amazon.SQS.Model.ReceiveMessageRequest>(y => y.QueueUrl == QueueUrl && y.WaitTimeSeconds == 3), It.IsAny<CancellationToken>()));
        sqs.Verify(x => x.ReceiveMessageAsync(It.Is<Amazon.SQS.Model.ReceiveMessageRequest>(y => y.QueueUrl == other && y.WaitTimeSeconds == 17), It.IsAny<CancellationToken>()));
    }

    private static ServiceProvider Provider(Action<IWarpBuilder<AwsTargetContext>> configure)
    {
        var services = new ServiceCollection();
        services.AddDbContext<AwsTargetContext>(x => x.UseInMemoryDatabase("aws-targets"));
        services.AddSingleton(Mock.Of<IAmazonSQS>());
        services.AddSingleton(Mock.Of<IAmazonSimpleNotificationService>());
        services.AddWarp<AwsTargetContext>(configure);

        return services.BuildServiceProvider();
    }

    public sealed class AwsTargetContext(DbContextOptions<AwsTargetContext> options) : DbContext(options);
}
