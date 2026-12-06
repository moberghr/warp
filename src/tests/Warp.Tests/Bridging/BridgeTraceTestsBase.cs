using Shouldly;
using Warp.Core.Bridging;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Bridging;

// The trace views draw the broker queue between a send job and the job it became on the other side (#441, §8.28):
// read from the jobs' own metadata, no span store.
[GenerateDatabaseTests]
public abstract class BridgeTraceTestsBase : IAsyncLifetime
{
    private const string Queue = "https://queue.example/000000000000/orders";

    private static readonly DateTime Basis = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;

    protected BridgeTraceTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task GetTrace_SendAndReceiveInOneTrace_PutsTheQueueWaitBetweenThem()
    {
        var trace = Guid.NewGuid();
        var sender = NewJob(trace, Basis, Target(Queue, "m-1"));
        var received = NewJob(trace, Basis.AddSeconds(4), Source(Queue, sentAt: "2026-12-01T10:00:01.0000000Z", senderJobId: sender.Id));
        await SaveAsync(sender, received);

        var result = await new TraceQueryService<TestContext>(_fixture.CreateContext()).GetTrace(trace, Ct);

        result.ShouldNotBeNull();
        result.BrokerCount.ShouldBe(1);
        var broker = result.Spans.Single(x => string.Equals(x.Source, "broker", StringComparison.Ordinal));
        broker.BrokerKind.ShouldBe("sqs");
        broker.Name.ShouldBe(Queue);
        broker.StartTime.ShouldBe(Basis.AddSeconds(1));
        broker.DurationMs.ShouldBe(3000);
        broker.ParentId.ShouldBe(sender.Id);
        result.Spans.Single(x => x.Id == received.Id).ParentId.ShouldBe(broker.Id);
    }

    [TimedFact]
    public async Task GetTrace_SentToATopicAndReceivedFromASubscribedQueue_TheQueueSpanNamesTheTopicItCameVia()
    {
        const string topic = "arn:aws:sns:us-east-1:000000000000:order-events";
        var trace = Guid.NewGuid();
        var sender = NewJob(trace, Basis, Target(topic, "sns-1", kind: "sns"));
        var source = Source(Queue, sentAt: "2026-12-01T10:00:01.0000000Z", senderJobId: sender.Id);
        source[BridgeMetadataKeys.SourceViaKind] = "sns";
        source[BridgeMetadataKeys.SourceViaAddress] = topic;
        source[BridgeMetadataKeys.SourceViaMessageId] = "sns-1";
        var received = NewJob(trace, Basis.AddSeconds(2), source);
        await SaveAsync(sender, received);

        var result = await new TraceQueryService<TestContext>(_fixture.CreateContext()).GetTrace(trace, Ct);

        result.ShouldNotBeNull();
        var broker = result.Spans.Single(x => string.Equals(x.Source, "broker", StringComparison.Ordinal));
        broker.Name.ShouldBe(Queue);
        broker.BrokerKind.ShouldBe("sqs");
        broker.BrokerViaKind.ShouldBe("sns");
        broker.BrokerViaAddress.ShouldBe(topic);
        broker.ParentId.ShouldBe(sender.Id);
    }

    [TimedFact]
    public async Task GetTrace_SendWithAMessageIdAndNoReceiverInTheTrace_EndsInASentLeafAfterTheJob()
    {
        var trace = Guid.NewGuid();
        var sender = NewJob(trace, Basis, Target(Queue, "m-1"));
        await SaveAsync(sender);

        var result = await new TraceQueryService<TestContext>(_fixture.CreateContext()).GetTrace(trace, Ct);

        result.ShouldNotBeNull();
        var broker = result.Spans.Single(x => string.Equals(x.Source, "broker", StringComparison.Ordinal));
        broker.Status.ShouldBe("Sent");
        broker.Name.ShouldBe(Queue);
        broker.ParentId.ShouldBe(sender.Id);
        broker.StartTime.ShouldBe(Basis);
    }

    [TimedFact]
    public async Task GetTrace_ForeignProducer_TheQueueIsTheOrigin()
    {
        var trace = Guid.NewGuid();
        var received = NewJob(trace, Basis, Source(Queue, sentAt: null, senderJobId: null));
        await SaveAsync(received);

        var result = await new TraceQueryService<TestContext>(_fixture.CreateContext()).GetTrace(trace, Ct);

        result.ShouldNotBeNull();
        var broker = result.Spans.Single(x => string.Equals(x.Source, "broker", StringComparison.Ordinal));
        broker.ParentId.ShouldBeNull();
        broker.DurationMs.ShouldBeNull();
        result.Spans.Single(x => x.Id == received.Id).ParentId.ShouldBe(broker.Id);
    }

    [TimedFact]
    public async Task GetTrace_SendWithoutAReceiverInTheTrace_DrawsTheTargetAsALeaf()
    {
        var trace = Guid.NewGuid();
        var sender = NewJob(trace, Basis, Target("arn:example:orders", null, kind: "sns"));
        var plain = NewJob(trace, Basis.AddSeconds(1), metadata: null);
        await SaveAsync(sender, plain);

        var result = await new TraceQueryService<TestContext>(_fixture.CreateContext()).GetTrace(trace, Ct);

        result.ShouldNotBeNull();
        result.JobCount.ShouldBe(2);
        var broker = result.Spans.Single(x => string.Equals(x.Source, "broker", StringComparison.Ordinal));
        broker.BrokerKind.ShouldBe("sns");
        broker.ParentId.ShouldBe(sender.Id);
        broker.Status.ShouldBe("NotSent");
    }

    [TimedFact]
    public async Task GetTraceGraph_BridgeJobs_CarryTheirSourceAndTarget()
    {
        var trace = Guid.NewGuid();
        var sender = NewJob(trace, Basis, Target(Queue, "m-1"));
        var received = NewJob(trace, Basis.AddSeconds(2), Source(Queue, sentAt: null, senderJobId: sender.Id));
        var plain = NewJob(trace, Basis.AddSeconds(3), metadata: new() { ["MaxRetries"] = 3 });
        await SaveAsync(sender, received, plain);

        var graph = await new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetTraceGraph(trace);

        graph.Jobs.Single(x => x.Id == sender.Id).BridgeTarget.ShouldNotBeNull().Address.ShouldBe(Queue);
        graph.Jobs.Single(x => x.Id == received.Id).BridgeSource.ShouldNotBeNull().SenderJobId.ShouldBe(sender.Id);
        graph.Jobs.Single(x => x.Id == plain.Id).BridgeSource.ShouldBeNull();
    }

    private static Dictionary<string, object> Target(string address, string? messageId, string kind = "sqs")
    {
        var metadata = new Dictionary<string, object>
        {
            [BridgeMetadataKeys.TargetKind] = kind,
            [BridgeMetadataKeys.TargetAddress] = address,
        };
        if (messageId is not null)
        {
            metadata[BridgeMetadataKeys.TargetMessageId] = messageId;
        }

        return metadata;
    }

    private static Dictionary<string, object> Source(string address, string? sentAt, Guid? senderJobId)
    {
        var metadata = new Dictionary<string, object>
        {
            [BridgeMetadataKeys.SourceKind] = "sqs",
            [BridgeMetadataKeys.SourceAddress] = address,
        };
        if (sentAt is not null)
        {
            metadata[BridgeMetadataKeys.SourceSentAt] = sentAt;
        }

        if (senderJobId is { } id)
        {
            metadata[BridgeMetadataKeys.SourceSenderJobId] = id.ToString();
        }

        return metadata;
    }

    private static Job NewJob(Guid trace, DateTime created, Dictionary<string, object>? metadata) => new()
    {
        Id = Guid.NewGuid(),
        Kind = JobKind.Job,
        Type = "OrderPlaced",
        CurrentState = State.Enqueued,
        CreateTime = created,
        ScheduleTime = created,
        Queue = "default",
        TraceId = trace,
        Metadata = MetadataSerializer.Serialize(metadata),
    };

    private async Task SaveAsync(params Job[] jobs)
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(jobs);
        await ctx.SaveChangesAsync(Ct);
    }
}
