using System.Text.Json;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Bridge.Aws;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.Bridging;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Provider.PostgreSql;
using Warp.Provider.Sqlite;
using Warp.Provider.SqlServer;
using Warp.Tests.Bridging;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using MessageAttributeValue = Amazon.SQS.Model.MessageAttributeValue;

namespace Warp.Tests.Bridge.Aws;

// The inbound listener against the emulator and a real database: one receive per test through PollOnceAsync,
// no running server.
[GenerateDatabaseTests]
[Trait("Category", "Sqs")]
public abstract class SqsListenerTestsBase : IAsyncLifetime
{
    private const string WarpQueue = "sqs-in";

    private readonly IDatabaseFixture _fixture;
    private readonly List<ServiceProvider> _providers = [];
    private SqsClientWithDroppedDeletes _sqs = null!;

    protected SqsListenerTestsBase(IDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.ResetAsync();
        _sqs = new SqsClientWithDroppedDeletes(await SharedFlociContainer.CreateSqsClientAsync(CT));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }

        _sqs.Dispose();
    }

    [TimedFact]
    public async Task PollOnceAsync_MappedMessage_CreatesOneJobAndDeletesTheMessage()
    {
        var (queueUrl, _) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", ct: CT);
        await SendPurchaseAsync(queueUrl, "o-1", extraAttributes: new() { ["tenant-hint"] = "t1" });
        var listener = CreateListener(queueUrl, x => x.Metadata((_, meta) => meta["tenant"] = "acme"));

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 1, Created: 1, Duplicates: 0, Unmapped: 0, Failed: 0, AcknowledgeFailures: 0));
        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.Queue.ShouldBe(WarpQueue);
        job.CurrentState.ShouldBe(State.Enqueued);
        job.Type.ShouldBe(typeof(BridgePurchaseEvent).AssemblyQualifiedName);
        JsonSerializer.Deserialize<BridgePurchaseEvent>(job.Message!)!.OrderId.ShouldBe("o-1");
        job.Metadata.ShouldNotBeNull();
        job.Metadata.ShouldContain("\"attr.tenant-hint\":\"t1\"");
        job.Metadata.ShouldContain("\"tenant\":\"acme\"");
        (await _fixture.CreateContext().Set<ReceivedMessage>().CountAsync(CT)).ShouldBe(1);
        (await CountMessagesAsync(queueUrl)).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_TraceParentAttribute_JobContinuesTheSendersTrace()
    {
        var (queueUrl, _) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", ct: CT);
        await SendPurchaseAsync(queueUrl, "o-1", extraAttributes: new() { [BridgeAttributeNames.TraceParent] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01" });
        var listener = CreateListener(queueUrl);

        await listener.PollOnceAsync(CT);

        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.TraceId.ShouldBe(new Guid("4bf92f3577b34da6a3ce929d0e0e4736"));

        // The parent is the listener's receive span, a child of the sender's.
        job.ParentSpanId.ShouldNotBeNull();
        job.ParentSpanId.ShouldNotBe("00f067aa0ba902b7");
    }

    [TimedFact]
    public async Task PollOnceAsync_RedeliveredMessage_CreatesNoSecondJob()
    {
        // Visibility 0: a message not deleted is visible again at once, so the redelivery needs no wait.
        var (queueUrl, _) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", new() { ["VisibilityTimeout"] = "0" }, CT);
        await SendPurchaseAsync(queueUrl, "o-1");
        var listener = CreateListener(queueUrl);
        _sqs.DropDeletes = true;
        (await listener.PollOnceAsync(CT)).Created.ShouldBe(1);
        _sqs.DropDeletes = false;

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 1, Created: 0, Duplicates: 1, Unmapped: 0, Failed: 0, AcknowledgeFailures: 0));
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(1);
        (await CountMessagesAsync(queueUrl)).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_DuplicateInBatchAlreadyInInbox_FallsBackAndCreatesOnlyTheNewJob()
    {
        var (queueUrl, _) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", new() { ["VisibilityTimeout"] = "0" }, CT);
        await SendPurchaseAsync(queueUrl, "o-1");
        var listener = CreateListener(queueUrl);
        _sqs.DropDeletes = true;
        (await listener.PollOnceAsync(CT)).Created.ShouldBe(1);
        _sqs.DropDeletes = false;
        await SendPurchaseAsync(queueUrl, "o-2");

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 2, Created: 1, Duplicates: 1, Unmapped: 0, Failed: 0, AcknowledgeFailures: 0));
        var orders = (await _fixture.CreateContext().Set<Job>().AsNoTracking().Select(x => x.Message).ToListAsync(CT))
            .Select(x => JsonSerializer.Deserialize<BridgePurchaseEvent>(x!)!.OrderId)
            .Order(StringComparer.Ordinal);
        orders.ShouldBe(["o-1", "o-2"]);
        (await CountMessagesAsync(queueUrl)).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_SameWarpMessageIdTwiceInOneReceive_CreatesOneJob()
    {
        var (queueUrl, _) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", ct: CT);
        var senderJobId = Guid.NewGuid().ToString();
        await SendPurchaseAsync(queueUrl, "o-1", extraAttributes: new() { [BridgeAttributeNames.WarpMessageId] = senderJobId });
        await SendPurchaseAsync(queueUrl, "o-1", extraAttributes: new() { [BridgeAttributeNames.WarpMessageId] = senderJobId });
        var listener = CreateListener(queueUrl);

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 2, Created: 1, Duplicates: 1, Unmapped: 0, Failed: 0, AcknowledgeFailures: 0));
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(1);
        (await CountMessagesAsync(queueUrl)).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_UnmappableMessage_StaysInTheQueue()
    {
        var (queueUrl, _) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", ct: CT);
        await _sqs.SendMessageAsync(
            new SendMessageRequest
            {
                QueueUrl = queueUrl,
                MessageBody = "{}",
                MessageAttributes = new() { ["Type"] = new MessageAttributeValue { DataType = "String", StringValue = "NobodyKnowsMe" } },
            },
            CT);
        var listener = CreateListener(queueUrl);

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 1, Created: 0, Duplicates: 0, Unmapped: 1, Failed: 0, AcknowledgeFailures: 0));
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(0);
        (await _fixture.CreateContext().Set<ReceivedMessage>().CountAsync(CT)).ShouldBe(0);
        (await CountMessagesAsync(queueUrl)).ShouldBe(1);
    }

    [TimedFact]
    public async Task PollOnceAsync_UnmappableMessagePastMaxReceiveCount_ReachesTheDeadLetterQueue()
    {
        var (dlqUrl, dlqArn) = await SharedFlociContainer.CreateQueueAsync(_sqs, "dlq", ct: CT);
        var redrive = JsonSerializer.Serialize(new { deadLetterTargetArn = dlqArn, maxReceiveCount = "1" });
        var (queueUrl, _) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", new() { ["VisibilityTimeout"] = "0", ["RedrivePolicy"] = redrive }, CT);
        await _sqs.SendMessageAsync(queueUrl, "not json", CT);
        var listener = CreateListener(queueUrl);
        (await listener.PollOnceAsync(CT)).Unmapped.ShouldBe(1);

        await listener.PollOnceAsync(CT);

        var dead = await _sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = dlqUrl, WaitTimeSeconds = 1 }, CT);
        dead.Messages.ShouldNotBeNull();
        dead.Messages.ShouldHaveSingleItem().Body.ShouldBe("not json");
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_SnsEnvelope_UnwrapsAndDeduplicatesOnTheSnsMessageId()
    {
        using var sns = await SharedFlociContainer.CreateSnsClientAsync(CT);
        var topic = await sns.CreateTopicAsync($"purchases-{Guid.NewGuid():N}", CT);
        var (queueUrl, queueArn) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", ct: CT);
        await sns.SubscribeAsync(new SubscribeRequest { TopicArn = topic.TopicArn, Protocol = "sqs", Endpoint = queueArn }, CT);
        var published = await sns.PublishAsync(
            new PublishRequest
            {
                TopicArn = topic.TopicArn,
                Message = JsonSerializer.Serialize(new BridgePurchaseEvent { OrderId = "o-sns", Amount = 5 }),
                MessageAttributes = new() { ["Type"] = new Amazon.SimpleNotificationService.Model.MessageAttributeValue { DataType = "String", StringValue = "PurchaseEvent" } },
            },
            CT);
        var listener = CreateListener(queueUrl, x => x.Mapper = SqsMappers.Sns(BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent")));

        var outcome = await listener.PollOnceAsync(CT);

        outcome.Created.ShouldBe(1);
        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        JsonSerializer.Deserialize<BridgePurchaseEvent>(job.Message!)!.OrderId.ShouldBe("o-sns");
        var inbox = await _fixture.CreateContext().Set<ReceivedMessage>().AsNoTracking().SingleAsync(CT);
        inbox.Id.ShouldBe(BridgeInboxId.Create(queueUrl, published.MessageId));
        var metadata = await SingleJobMetadataAsync();
        metadata[BridgeMetadataKeys.SourceViaMessageId].GetString().ShouldBe(published.MessageId);
        metadata[BridgeMetadataKeys.SourceViaAddress].GetString().ShouldBe(topic.TopicArn);
    }

    [TimedFact]
    public async Task PollOnceAsync_SnsEnvelopeTraceParentAndAnXRayHeader_JobContinuesTheSendersTrace()
    {
        // An enveloped message from a topic with X-Ray active tracing: SQS adds AWSTraceHeader, the sender's traceparent
        // is in the envelope. The sender's wins.
        var (queueUrl, _) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", ct: CT);
        var envelope = new
        {
            Type = "Notification",
            MessageId = Guid.NewGuid().ToString(),
            TopicArn = "arn:aws:sns:us-east-1:000000000000:purchases",
            Message = JsonSerializer.Serialize(new BridgePurchaseEvent { OrderId = "o-1", Amount = 5 }),
            MessageAttributes = new Dictionary<string, object>
            {
                ["Type"] = new { Type = "String", Value = "PurchaseEvent" },
                [BridgeAttributeNames.TraceParent] = new { Type = "String", Value = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01" },
            },
        };
        await _sqs.SendMessageAsync(
            new SendMessageRequest
            {
                QueueUrl = queueUrl,
                MessageBody = JsonSerializer.Serialize(envelope),
                MessageSystemAttributes = new()
                {
                    ["AWSTraceHeader"] = new MessageSystemAttributeValue { DataType = "String", StringValue = "Root=1-5759e988-bd862e3fe1be46a994272793;Parent=53995c3f42cd8ad8;Sampled=1" },
                },
            },
            CT);
        var listener = CreateListener(queueUrl, x => x.Mapper = SqsMappers.Sns(BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent")));

        await listener.PollOnceAsync(CT);

        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.TraceId.ShouldBe(new Guid("4bf92f3577b34da6a3ce929d0e0e4736"));
    }

    [TimedFact]
    public async Task PollOnceAsync_WarpSendPublishedTwiceThroughATopicWithoutRawDelivery_OneJobOneDuplicateInTheSendersTrace()
    {
        var (queueUrl, topicArn) = await SubscribedQueueAsync(rawDelivery: false);
        var sender = await PublishWarpSendTwiceAsync(topicArn);
        var listener = CreateListener(queueUrl, x => x.Mapper = SqsMappers.Sns(BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent")));

        var outcome = await PollUntilReceivedAsync(listener, 2);

        outcome.ShouldBe((Created: 1, Duplicates: 1));
        await AssertTheSendersJobAsync(queueUrl, sender);
        var metadata = await SingleJobMetadataAsync();
        metadata[BridgeMetadataKeys.SourceViaKind].GetString().ShouldBe("sns");
        metadata[BridgeMetadataKeys.SourceViaAddress].GetString().ShouldBe(topicArn);
    }

    [TimedFact]
    public async Task PollOnceAsync_WarpSendPublishedTwiceThroughATopicWithRawDelivery_OneJobOneDuplicateInTheSendersTrace()
    {
        // Raw delivery: SNS copies the message attributes to SQS message attributes; there is no envelope to unwrap.
        var (queueUrl, topicArn) = await SubscribedQueueAsync(rawDelivery: true);
        var sender = await PublishWarpSendTwiceAsync(topicArn);
        var listener = CreateListener(queueUrl);

        var outcome = await PollUntilReceivedAsync(listener, 2);

        outcome.ShouldBe((Created: 1, Duplicates: 1));
        await AssertTheSendersJobAsync(queueUrl, sender);
        (await SingleJobMetadataAsync()).ContainsKey(BridgeMetadataKeys.SourceViaKind).ShouldBeFalse();
    }

    [TimedFact]
    public async Task PollOnceAsync_WarpMetadataOnAQueueMessage_RestoresTheSendersKeys()
    {
        var (queueUrl, _) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", ct: CT);
        await SendPurchaseAsync(queueUrl, "o-1", extraAttributes: new() { [BridgeAttributeNames.WarpMetadata] = "{\"tenant\":\"t1\",\"priority\":true}" });
        var listener = CreateListener(queueUrl);

        await listener.PollOnceAsync(CT);

        var metadata = await SingleJobMetadataAsync();
        metadata["tenant"].GetString().ShouldBe("t1");
        metadata["priority"].GetBoolean().ShouldBeTrue();
        metadata.ContainsKey(BridgeMetadataKeys.AttributePrefix + BridgeAttributeNames.WarpMetadata).ShouldBeFalse();
    }

    [TimedFact]
    public async Task PollOnceAsync_MappedMessage_RecordsTheSourceFactsAsMetadata()
    {
        var (queueUrl, _) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", ct: CT);
        var senderJobId = Guid.NewGuid().ToString();
        var before = DateTime.UtcNow.AddMinutes(-1);
        var sent = await SendPurchaseAsync(queueUrl, "o-1", extraAttributes: new() { [BridgeAttributeNames.WarpMessageId] = senderJobId });
        var listener = CreateListener(queueUrl);

        await listener.PollOnceAsync(CT);

        var metadata = await SingleJobMetadataAsync();
        metadata[BridgeMetadataKeys.SourceAddress].GetString().ShouldBe(queueUrl);
        metadata[BridgeMetadataKeys.SourceMessageId].GetString().ShouldBe(sent.MessageId);
        metadata[BridgeMetadataKeys.SourceSenderJobId].GetString().ShouldBe(senderJobId);
        metadata[BridgeMetadataKeys.SourceAttempt].GetInt32().ShouldBe(1);
        metadata[BridgeMetadataKeys.SourceSentAt].GetDateTime().ShouldBeGreaterThan(before);
        metadata.ContainsKey(BridgeMetadataKeys.SourceViaKind).ShouldBeFalse();
    }

    [TimedFact]
    public async Task PollOnceAsync_NoTraceHeader_JobStartsItsOwnTrace()
    {
        var (queueUrl, _) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", ct: CT);
        await SendPurchaseAsync(queueUrl, "o-1");
        var listener = CreateListener(queueUrl);

        await listener.PollOnceAsync(CT);

        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.TraceId.ShouldBe(job.Id);
        job.ParentSpanId.ShouldBeNull();
    }

    private BridgeListenerService<TestContext> CreateListener(string queueUrl, Action<SqsListenerOptions>? configure = null)
    {
        using var probe = _fixture.CreateContext();
        var connectionString = probe.Database.GetConnectionString()!;
        var isPostgres = probe.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;
        var isSqlite = probe.Database.IsSqlite();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(options =>
        {
            if (isPostgres)
            {
                options.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
            }
            else if (isSqlite)
            {
                options.UseSqlite(connectionString);
            }
            else
            {
                options.UseSqlServer(connectionString);
            }
        });
        services.AddSingleton<IAmazonSQS>(_sqs);

        // What a server registers: the listener's own context (§2.14).
        var serverBuilder = new DbContextOptionsBuilder<TestContext>();
        if (isPostgres)
        {
            serverBuilder.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
        }
        else if (isSqlite)
        {
            serverBuilder.UseSqlite(connectionString);
        }
        else
        {
            serverBuilder.UseSqlServer(connectionString);
        }

        var serverOptions = serverBuilder.Options;
        services.AddScoped<IWarpServerContext>(_ => new OwnedServerContext(new TestContext(serverOptions)));
        services.AddWarp<TestContext>(opt =>
        {
            if (isPostgres)
            {
                opt.UsePostgreSql();
            }
            else if (isSqlite)
            {
                opt.UseSqlite();
            }
            else
            {
                opt.UseSqlServer();
            }

            opt.AddSqsListener(queueUrl, x =>
            {
                x.Queue = WarpQueue;
                x.WaitTimeSeconds = 1;
                x.Mapper = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent");
                configure?.Invoke(x);
            });
        });

        var provider = services.BuildServiceProvider(validateScopes: true);
        _providers.Add(provider);

        return provider.GetServices<WarpBackgroundService>()
            .OfType<BridgeListenerService<TestContext>>()
            .Single();
    }

    private async Task<(string QueueUrl, string TopicArn)> SubscribedQueueAsync(bool rawDelivery)
    {
        using var sns = await SharedFlociContainer.CreateSnsClientAsync(CT);
        var topic = await sns.CreateTopicAsync($"purchases-{Guid.NewGuid():N}", CT);
        var (queueUrl, queueArn) = await SharedFlociContainer.CreateQueueAsync(_sqs, "in", ct: CT);
        await sns.SubscribeAsync(
            new SubscribeRequest
            {
                TopicArn = topic.TopicArn,
                Protocol = "sqs",
                Endpoint = queueArn,
                Attributes = rawDelivery ? new() { ["RawMessageDelivery"] = "true" } : null,
            },
            CT);

        return (queueUrl, topic.TopicArn);
    }

    // What a retried Warp send through a topic does: two publishes of one message, each a new SNS MessageId, both
    // carrying the sending job's warp-message-id and traceparent.
    private static async Task<(Guid JobId, Guid TraceId)> PublishWarpSendTwiceAsync(string topicArn)
    {
        using var sns = await SharedFlociContainer.CreateSnsClientAsync(CT);
        var broker = new SnsBridgeBroker(sns);
        var sender = (JobId: Guid.NewGuid(), TraceId: Guid.NewGuid());
        var message = new BridgeOutgoingMessage
        {
            Body = JsonSerializer.Serialize(new BridgePurchaseEvent { OrderId = "o-topic", Amount = 5 }),
            Attributes = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Type"] = "PurchaseEvent",
                [BridgeAttributeNames.WarpMessageId] = sender.JobId.ToString(),
                [BridgeAttributeNames.TraceParent] = $"00-{sender.TraceId:N}-00f067aa0ba902b7-01",
                [BridgeAttributeNames.WarpMetadata] = "{\"tenant\":\"t1\"}",
            },
        };
        var first = await broker.SendAsync(topicArn, message, CT);
        var second = await broker.SendAsync(topicArn, message, CT);
        first.MessageId.ShouldNotBe(second.MessageId);

        return sender;
    }

    // The two publishes may arrive in one receive or two; a bounded number of long polls, no sleep.
    private static async Task<(int Created, int Duplicates)> PollUntilReceivedAsync(BridgeListenerService<TestContext> listener, int expected)
    {
        var received = 0;
        var created = 0;
        var duplicates = 0;
        for (var i = 0; i < 5 && received < expected; i++)
        {
            var outcome = await listener.PollOnceAsync(CT);
            received += outcome.Received;
            created += outcome.Created;
            duplicates += outcome.Duplicates;
        }

        received.ShouldBe(expected);

        return (created, duplicates);
    }

    private async Task AssertTheSendersJobAsync(string queueUrl, (Guid JobId, Guid TraceId) sender)
    {
        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        JsonSerializer.Deserialize<BridgePurchaseEvent>(job.Message!)!.OrderId.ShouldBe("o-topic");
        job.TraceId.ShouldBe(sender.TraceId);
        var inbox = await _fixture.CreateContext().Set<ReceivedMessage>().AsNoTracking().SingleAsync(CT);
        inbox.Id.ShouldBe(BridgeInboxId.Create(queueUrl, sender.JobId.ToString()));
        var metadata = await SingleJobMetadataAsync();
        metadata[BridgeMetadataKeys.SourceSenderJobId].GetString().ShouldBe(sender.JobId.ToString());
        metadata["tenant"].GetString().ShouldBe("t1", "the sender's metadata crosses the topic");
    }

    private async Task<Dictionary<string, JsonElement>> SingleJobMetadataAsync()
    {
        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.Metadata.ShouldNotBeNull();

        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(job.Metadata)!;
    }

    private async Task<SendMessageResponse> SendPurchaseAsync(string queueUrl, string orderId, Dictionary<string, string>? extraAttributes = null)
    {
        var attributes = new Dictionary<string, MessageAttributeValue>(StringComparer.Ordinal)
        {
            ["Type"] = new() { DataType = "String", StringValue = "PurchaseEvent" },
        };
        foreach (var (name, value) in extraAttributes ?? [])
        {
            attributes[name] = new() { DataType = "String", StringValue = value };
        }

        // camelCase, as a non-.NET sender would write it.
        return await _sqs.SendMessageAsync(
            new SendMessageRequest
            {
                QueueUrl = queueUrl,
                MessageBody = $"{{\"orderId\":\"{orderId}\",\"amount\":12.5}}",
                MessageAttributes = attributes,
            },
            CT);
    }

    // Visible + in flight: a message the listener left behind is in flight until its visibility timeout ends.
    private async Task<int> CountMessagesAsync(string queueUrl)
    {
        var attributes = await _sqs.GetQueueAttributesAsync(queueUrl, ["ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible"], CT);

        return attributes.ApproximateNumberOfMessages + attributes.ApproximateNumberOfMessagesNotVisible;
    }
}
