using Amazon.SQS;
using Amazon.SQS.Model;
using Moq;
using Shouldly;
using Warp.Bridge.Aws;
using Warp.Core.Bridging;

namespace Warp.Tests.Bridge.Aws;

// The SQS side of the broker seam, against a stubbed IAmazonSQS: request shapes, result mapping, and the faults an
// emulator cannot produce on demand (a partial batch delete, an empty receive).
[Trait("Category", "NoDb")]
public class SqsBridgeBrokerTests
{
    private const string QueueUrl = "https://sqs.eu-west-1.amazonaws.com/000000000000/in";

    private readonly Mock<IAmazonSQS> _sqs = new();

    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task ReceiveAsync_Message_MapsAttributesSentTimeAttemptAndXRayTrace()
    {
        ReceiveReturns(new Message
        {
            MessageId = "m-1",
            ReceiptHandle = "rh-1",
            Body = "{}",
            MessageAttributes = new() { ["Type"] = new MessageAttributeValue { DataType = "String", StringValue = "PurchaseEvent" } },
            Attributes = new()
            {
                ["SentTimestamp"] = "1764669600000",
                ["ApproximateReceiveCount"] = "3",
                ["AWSTraceHeader"] = "Root=1-5759e988-bd862e3fe1be46a994272793;Parent=53995c3f42cd8ad8;Sampled=1",
            },
        });

        var received = await Broker(waitTimeSeconds: 7).ReceiveAsync(QueueUrl, 10, CT);

        var message = received.ShouldHaveSingleItem();
        message.MessageId.ShouldBe("m-1");
        message.AcknowledgeToken.ShouldBe("rh-1");
        message.Attributes["Type"].ShouldBe("PurchaseEvent");
        message.SentAt.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(1764669600000).UtcDateTime);
        message.DeliveryAttempt.ShouldBe(3);
        message.TraceParent.ShouldBe("00-5759e988bd862e3fe1be46a994272793-53995c3f42cd8ad8-01");
        _sqs.Verify(x => x.ReceiveMessageAsync(It.Is<ReceiveMessageRequest>(y => y.WaitTimeSeconds == 7 && y.QueueUrl == QueueUrl), It.IsAny<CancellationToken>()));
    }

    [TimedFact]
    public async Task ReceiveAsync_TraceParentAttributeAndAnXRayHeader_TheTraceParentWins()
    {
        ReceiveReturns(new Message
        {
            MessageId = "m-1",
            ReceiptHandle = "rh-1",
            Body = "{}",
            MessageAttributes = new() { ["traceparent"] = new MessageAttributeValue { DataType = "String", StringValue = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01" } },
            Attributes = new() { ["AWSTraceHeader"] = "Root=1-5759e988-bd862e3fe1be46a994272793;Parent=53995c3f42cd8ad8;Sampled=1" },
        });

        var received = await Broker().ReceiveAsync(QueueUrl, 10, CT);

        received.ShouldHaveSingleItem().TraceParent.ShouldBe("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
    }

    [TimedFact]
    public async Task GetDepthAsync_QueueAttributes_ReadsVisibleAndInFlightWithoutAnAge()
    {
        GetQueueAttributesRequest? request = null;
        _sqs.Setup(x => x.GetQueueAttributesAsync(It.IsAny<GetQueueAttributesRequest>(), It.IsAny<CancellationToken>()))
            .Callback<GetQueueAttributesRequest, CancellationToken>((r, _) => request = r)
            .ReturnsAsync(new GetQueueAttributesResponse
            {
                Attributes = new Dictionary<string, string>
                {
                    ["ApproximateNumberOfMessages"] = "17",
                    ["ApproximateNumberOfMessagesNotVisible"] = "4",
                },
            });

        var depth = await Broker().GetDepthAsync(QueueUrl, CT);

        depth.ShouldBe(new BridgeQueueDepth(17, 4, null));
        request.ShouldNotBeNull().QueueUrl.ShouldBe(QueueUrl);
        request.AttributeNames.ShouldBe(["ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible"]);
    }

    [TimedFact]
    public async Task GetDepthAsync_NoAttributes_ReadsAnEmptyQueue()
    {
        _sqs.Setup(x => x.GetQueueAttributesAsync(It.IsAny<GetQueueAttributesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetQueueAttributesResponse());

        (await Broker().GetDepthAsync(QueueUrl, CT)).ShouldBe(new BridgeQueueDepth(0, null, null));
    }

    [TimedFact]
    public async Task ReceiveAsync_EmptyResponse_ReturnsNothing()
    {
        _sqs.Setup(x => x.ReceiveMessageAsync(It.IsAny<ReceiveMessageRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiveMessageResponse());

        var received = await Broker().ReceiveAsync(QueueUrl, 10, CT);

        received.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task AcknowledgeAsync_OneEntryFails_ReportsThatMessage()
    {
        _sqs.Setup(x => x.DeleteMessageBatchAsync(It.IsAny<DeleteMessageBatchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteMessageBatchResponse
            {
                Successful = [new DeleteMessageBatchResultEntry { Id = "0" }],
                Failed = [new BatchResultErrorEntry { Id = "1", Code = "ReceiptHandleIsInvalid", Message = "expired", SenderFault = true }],
            });

        var failures = await Broker().AcknowledgeAsync(QueueUrl, [Received("m-1"), Received("m-2")], CT);

        failures.ShouldBe([new BridgeAcknowledgeFailure("m-2", "ReceiptHandleIsInvalid", "expired")]);
    }

    [TimedFact]
    public async Task SendAsync_Message_SendsStringAttributesAndReturnsTheMessageId()
    {
        SendMessageRequest? sent = null;
        _sqs.Setup(x => x.SendMessageAsync(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .Callback<SendMessageRequest, CancellationToken>((request, _) => sent = request)
            .ReturnsAsync(new SendMessageResponse { MessageId = "sqs-1" });

        var result = await Broker().SendAsync(QueueUrl, new BridgeOutgoingMessage { Body = "{}", Attributes = new Dictionary<string, string> { ["Type"] = "X" } }, CT);

        result.MessageId.ShouldBe("sqs-1");
        sent.ShouldNotBeNull();
        sent.MessageAttributes["Type"].DataType.ShouldBe("String");
        sent.MessageAttributes["Type"].StringValue.ShouldBe("X");
    }

    [TimedFact]
    public void Describe_QueueUrl_NamesTheQueue()
    {
        Broker().Describe(QueueUrl).ShouldBe(new BridgeEndpoint("sqs", QueueUrl, "in"));
    }

    private SqsBridgeBroker Broker(int waitTimeSeconds = 20)
    {
        var settings = new SqsReceiveSettings();
        settings.Set(QueueUrl, waitTimeSeconds);

        return new SqsBridgeBroker(_sqs.Object, settings);
    }

    private void ReceiveReturns(params Message[] messages) =>
        _sqs.Setup(x => x.ReceiveMessageAsync(It.IsAny<ReceiveMessageRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiveMessageResponse { Messages = [.. messages] });

    private static BridgeReceivedMessage Received(string id) =>
        new()
        {
            MessageId = id,
            Body = "{}",
            AcknowledgeToken = $"rh-{id}",
        };
}
