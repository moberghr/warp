using Shouldly;
using Warp.Core.Bridging;
using Warp.Core.Handlers;

namespace Warp.Tests.Bridging;

[Trait("Category", "NoDb")]
public class BridgeQueueKeysTests
{
    private const string Tier = ":m5:2026-12-01-10-05";

    [TimedFact]
    public void QueueId_SameKindAndAddress_IsStableAndShort()
    {
        var id = BridgeQueueKeys.QueueId("sqs", "https://queue.example/000000000000/orders");

        id.ShouldBe(BridgeQueueKeys.QueueId("sqs", "https://queue.example/000000000000/orders"));
        id.Length.ShouldBe(16);
        id.ShouldNotBe(BridgeQueueKeys.QueueId("sns", "https://queue.example/000000000000/orders"));
    }

    [TimedFact]
    public void TryParse_CountKey_ReadsQueueAndToken()
    {
        var key = BridgeQueueKeys.History("abc", BridgeQueueKeys.Received, string.Empty);

        BridgeQueueKeys.TryParse(key, out var queueId, out var token, out var histogram, out _).ShouldBeTrue();

        (queueId, token, histogram).ShouldBe(("abc", BridgeQueueKeys.Received, (string?)null));
    }

    [TimedFact]
    public void TryParse_HistogramKey_ReadsQueueHistogramAndBucket()
    {
        var key = BridgeQueueKeys.Histogram("abc", BridgeQueueKeys.WaitHistogram, 2500, string.Empty);

        BridgeQueueKeys.TryParse(key, out var queueId, out var token, out var histogram, out var upperMs).ShouldBeTrue();

        (queueId, token, histogram, upperMs).ShouldBe(("abc", (string?)null, BridgeQueueKeys.WaitHistogram, 2500));
    }

    [TimedFact]
    public void TryParse_OtherFamily_IsFalse()
    {
        BridgeQueueKeys.TryParse("qwait:default:hist:count", out _, out _, out _, out _).ShouldBeFalse();
    }

    [TimedFact]
    public void BucketFor_LongWait_ReachesTheDayRung()
    {
        BridgeQueueKeys.BucketFor(2 * 3_600_000).ShouldBe(21_600_000);
        BridgeQueueKeys.BucketFor(-5).ShouldBe(5);
        BridgeQueueKeys.BucketFor(double.MaxValue).ShouldBe(int.MaxValue);
    }

    [TimedFact]
    public void Percentile_WalksTheLadder()
    {
        var buckets = new Dictionary<int, long> { [100] = 50, [1000] = 45, [60000] = 5 };

        BridgeQueueKeys.Percentile(buckets, 50).ShouldBe(100);
        BridgeQueueKeys.Percentile(buckets, 95).ShouldBe(1000);
        BridgeQueueKeys.Percentile(buckets, 99).ShouldBe(60000);
        BridgeQueueKeys.Percentile(new Dictionary<int, long>(), 50).ShouldBeNull();
    }

    [TimedFact]
    public void Merge_SameKeyTwice_AddsOneRowWithTheSum()
    {
        var merged = BridgeQueueKeys.Merge(
        [
            BridgeQueueKeys.Count("q", BridgeQueueKeys.Received, 2, Tier),
            BridgeQueueKeys.Count("q", BridgeQueueKeys.Received, 3, Tier),
            BridgeQueueKeys.Count("q", BridgeQueueKeys.Duplicate, 0, Tier),
        ]).ToList();

        merged.ShouldHaveSingleItem().Value.ShouldBe(5);
    }

    [TimedFact]
    public void FlusherCounters_FailedSend_CountsTheFailureAndItsDuration()
    {
        var sample = new BridgeSendSample("sqs", "q", Succeeded: false, DurationMs: 40, new DateTime(2026, 12, 1, 10, 7, 0, DateTimeKind.Utc));

        var keys = BridgeSendStatsFlusher.Counters(sample, fineMinutes: 5).Select(x => x.Key).ToList();

        var id = BridgeQueueKeys.QueueId("sqs", "q");
        keys.ShouldBe([BridgeQueueKeys.History(id, BridgeQueueKeys.SendFailed, Tier), BridgeQueueKeys.Histogram(id, BridgeQueueKeys.SendHistogram, 50, Tier)]);
    }

    [TimedFact]
    public async Task SendHandler_SuccessAndFailure_RecordOneSampleEach()
    {
        var broker = new InMemoryBridgeBroker();
        var recorder = new BridgeSendRecorder();
        var registration = new BridgeSendRegistration(typeof(BridgeOutboundCommand), InMemoryBridgeBroker.Kind, "memory://out", new BridgeSendOptions(typeof(BridgeOutboundCommand)));
        var handler = new BridgeSendHandler<BridgeOutboundCommand>(broker, registration, new JobContext { JobId = Guid.NewGuid(), TraceId = Guid.NewGuid() }, recorder, TimeProvider.System);

        await handler.HandleAsync(new BridgeOutboundCommand { OrderId = "o-1" }, CancellationToken.None);
        broker.SendException = new InvalidOperationException("down");
        await Should.ThrowAsync<InvalidOperationException>(() => handler.HandleAsync(new BridgeOutboundCommand { OrderId = "o-2" }, CancellationToken.None));

        recorder.Reader.TryRead(out var first).ShouldBeTrue();
        recorder.Reader.TryRead(out var second).ShouldBeTrue();
        (first!.Kind, first.Address, first.Succeeded).ShouldBe((InMemoryBridgeBroker.Kind, "memory://out", true));
        second!.Succeeded.ShouldBeFalse();
        recorder.Reader.TryRead(out _).ShouldBeFalse();
    }
}
