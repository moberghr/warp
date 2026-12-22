using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.Bridging;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Provider.PostgreSql;
using Warp.Provider.Sqlite;
using Warp.Provider.SqlServer;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.Bridging;

// Core's bridge listener against an in-memory broker and a real database: one receive per test through
// PollOnceAsync, no running server.
[GenerateDatabaseTests]
public abstract class BridgeListenerTestsBase : IAsyncLifetime
{
    private const string Address = "memory://in";
    private const string WarpQueue = "bridge-in";

    private readonly IDatabaseFixture _fixture;
    private readonly InMemoryBridgeBroker _broker = new();
    private ServiceProvider? _provider;
    private int _hostContextResolutions;

    protected BridgeListenerTestsBase(IDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }
    }

    [TimedFact]
    public async Task PollOnceAsync_MappedMessage_CreatesOneJobAndAcknowledges()
    {
        AddPurchase("o-1", new() { ["tenant-hint"] = "t1" });
        var listener = CreateListener(x => x.Metadata((_, meta) => meta["tenant"] = "acme"));

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 1, Created: 1, Duplicates: 0, Unmapped: 0, Failed: 0, AcknowledgeFailures: 0));
        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.Queue.ShouldBe(WarpQueue);
        job.CurrentState.ShouldBe(State.Enqueued);
        JsonSerializer.Deserialize<BridgePurchaseEvent>(job.Message!)!.OrderId.ShouldBe("o-1");
        var metadata = Metadata(job);
        metadata[BridgeMetadataKeys.AttributePrefix + "tenant-hint"].GetString().ShouldBe("t1");
        metadata["tenant"].GetString().ShouldBe("acme");
        var inbox = await _fixture.CreateContext().Set<ReceivedMessage>().AsNoTracking().SingleAsync(CT);
        inbox.Source.ShouldBe(Address);
        _broker.Count(Address).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_MappedAndUnmappableMessages_NeverResolvesTheHostsContext()
    {
        AddPurchase("o-1");
        _broker.Add(Address, "{}", new() { ["Type"] = "NobodyKnowsMe" });
        var listener = CreateListener();

        // The one sanctioned read of TContext (§2.14): the Warp contexts' table and column names, read once per host
        // when EF first builds a Warp context's model. EF caches that model per process, so left lazy it lands on
        // whichever test builds it first, this one included when it runs first. Taken up front, it counts here.
        _provider!.GetRequiredService<IWarpServerModelNames>().GetNames(typeof(Job)).ShouldNotBeNull();
        Volatile.Read(ref _hostContextResolutions).ShouldBe(1, "the model names are read from the host's context, once");
        Volatile.Write(ref _hostContextResolutions, 0);

        var outcome = await listener.PollOnceAsync(CT);

        outcome.Created.ShouldBe(1);
        Volatile.Read(ref _hostContextResolutions).ShouldBe(0, "the listener runs on the server context, never the host's TContext (§2.14)");
    }

    [TimedFact]
    public async Task PollOnceAsync_WarpMetadataAttribute_RestoresTheSendersKeysUnderWarpsSourceFactsAndTheHook()
    {
        AddPurchase("o-1", new() { [BridgeAttributeNames.WarpMetadata] = "{\"tenant\":\"t1\",\"count\":3,\"region\":\"eu\",\"WarpSourceKind\":\"forged\"}" });
        var listener = CreateListener(x => x.Metadata((_, meta) => meta["region"] = "us"));

        await listener.PollOnceAsync(CT);

        var metadata = Metadata(await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT));
        metadata["tenant"].GetString().ShouldBe("t1");
        metadata["count"].GetInt32().ShouldBe(3);
        metadata["region"].GetString().ShouldBe("us", "the listener's Metadata hook overrides a sender's key");
        metadata[BridgeMetadataKeys.SourceKind].GetString().ShouldBe(InMemoryBridgeBroker.Kind);
        metadata.ContainsKey(BridgeMetadataKeys.AttributePrefix + BridgeAttributeNames.WarpMetadata).ShouldBeFalse();
    }

    [TimedFact]
    public async Task PollOnceAsync_MessageWithoutWarpMetadata_CopiesItsAttributesAsAttr()
    {
        AddPurchase("o-1", new() { ["tenant"] = "t1" });
        var listener = CreateListener();

        await listener.PollOnceAsync(CT);

        var metadata = Metadata(await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT));
        metadata[BridgeMetadataKeys.AttributePrefix + "tenant"].GetString().ShouldBe("t1");
        metadata.ContainsKey("tenant").ShouldBeFalse();
    }

    [TimedFact]
    public async Task PollOnceAsync_MappedMessage_RecordsTheSourceFacts()
    {
        var senderJobId = Guid.NewGuid().ToString();
        var sentAt = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
        var messageId = AddPurchase("o-1", new() { [BridgeAttributeNames.WarpMessageId] = senderJobId }, sentAt: sentAt);
        var listener = CreateListener();

        await listener.PollOnceAsync(CT);

        var metadata = Metadata(await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT));
        metadata[BridgeMetadataKeys.SourceKind].GetString().ShouldBe(InMemoryBridgeBroker.Kind);
        metadata[BridgeMetadataKeys.SourceAddress].GetString().ShouldBe(Address);
        metadata[BridgeMetadataKeys.SourceMessageId].GetString().ShouldBe(messageId);
        metadata[BridgeMetadataKeys.SourceSentAt].GetDateTime().ShouldBe(sentAt);
        metadata[BridgeMetadataKeys.SourceAttempt].GetInt32().ShouldBe(1);
        metadata[BridgeMetadataKeys.SourceSenderJobId].GetString().ShouldBe(senderJobId);
        metadata.ContainsKey(BridgeMetadataKeys.SourceViaKind).ShouldBeFalse();
    }

    [TimedFact]
    public async Task PollOnceAsync_MappedMessage_WritesTheInboxRowTheQueuePageLists()
    {
        var sentAt = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
        var messageId = AddPurchase("o-1", sentAt: sentAt);
        var listener = CreateListener();

        await listener.PollOnceAsync(CT);

        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        var inbox = await _fixture.CreateContext().Set<ReceivedMessage>().AsNoTracking().SingleAsync(CT);
        inbox.QueueId.ShouldBe(BridgeQueueKeys.QueueId(InMemoryBridgeBroker.Kind, Address));
        inbox.JobId.ShouldBe(job.Id);
        inbox.MessageId.ShouldBe(messageId);
        inbox.TypeName.ShouldBe("PurchaseEvent");
        inbox.SentAt.ShouldBe(sentAt);
    }

    [TimedFact]
    public async Task RecentMessagesAsync_PagesNewestFirstForOneQueueWithTheJobsState()
    {
        AddPurchase("o-1");
        AddPurchase("o-2");
        AddPurchase("o-3");
        var listener = CreateListener();
        await listener.PollOnceAsync(CT);
        AddPurchase("o-4");
        await listener.PollOnceAsync(CT);
        var queueId = BridgeQueueKeys.QueueId(InMemoryBridgeBroker.Kind, Address);
        await using (var ctx = _fixture.CreateContext())
        {
            // Another queue's row, newer than all of them: never listed here.
            ctx.Set<ReceivedMessage>().Add(new ReceivedMessage { Id = Guid.NewGuid(), Source = "memory://other", ReceivedAt = DateTime.UtcNow.AddMinutes(5), QueueId = "0000000000000000" });
            await ctx.SaveChangesAsync(CT);
        }

        var newest = await _fixture.CreateContext().Set<ReceivedMessage>().AsNoTracking().Where(x => x.QueueId == queueId).OrderByDescending(x => x.ReceivedAt).FirstAsync(CT);
        await _fixture.CreateContext().Set<Job>().Where(x => x.Id == newest.JobId).ExecuteDeleteAsync(CT);
        await using var scope = _provider!.CreateAsyncScope();
        var query = scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>();

        var first = await query.RecentMessagesAsync(queueId, before: null, limit: 2, CT);
        var second = await query.RecentMessagesAsync(queueId, first.Next, limit: 2, CT);

        first.Items.Count.ShouldBe(2);
        first.Items[0].JobId.ShouldBe(newest.JobId);
        first.Items[0].JobState.ShouldBeNull();
        first.Items[1].JobState.ShouldBe(State.Enqueued);
        first.Items[1].TypeName.ShouldBe("PurchaseEvent");
        first.Items[1].JobType.ShouldNotBeNull().ShouldStartWith(typeof(BridgePurchaseEvent).FullName!);
        first.Items[0].JobType.ShouldBeNull();
        first.Next.ShouldNotBeNull();
        second.Items.Count.ShouldBe(2);
        second.Next.ShouldBeNull();
        var all = first.Items.Concat(second.Items).ToList();
        all.Select(x => x.JobId).Distinct().Count().ShouldBe(4);
        all.Select(x => x.ReceivedAt).ShouldBeInOrder(SortDirection.Descending);
    }

    [TimedFact]
    public async Task BridgeSendStatsFlusher_SuccessfulSends_WriteSentRows_FailedSendsDoNot()
    {
        await using var services = CreateServices(addListener: false);
        var recorder = new BridgeSendRecorder();
        var flusher = new BridgeSendStatsFlusher(
            recorder,
            services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            services.GetRequiredService<IOptions<WarpConfiguration>>(),
            NullLogger<BridgeSendStatsFlusher>.Instance);
        var jobId = Guid.NewGuid();
        var sentAt = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);

        // Not started: StopAsync drains what is queued, in one flush with the drain budget's token (no race with a loop).
        recorder.Record(new BridgeSendSample(InMemoryBridgeBroker.Kind, "memory://out", Succeeded: true, 12.6, sentAt) { JobId = jobId, MessageId = "sent-1", TypeName = "OrderPlaced" });
        recorder.Record(new BridgeSendSample(InMemoryBridgeBroker.Kind, "memory://out", Succeeded: false, 30, sentAt) { JobId = Guid.NewGuid() });
        await flusher.StopAsync(CT);

        var row = await _fixture.CreateContext().Set<SentMessage>().AsNoTracking().SingleAsync(CT);
        (row.QueueId, row.JobId, row.MessageId, row.TypeName, row.DurationMs, row.SentAt)
            .ShouldBe((BridgeQueueKeys.QueueId(InMemoryBridgeBroker.Kind, "memory://out"), jobId, "sent-1", "OrderPlaced", 13, sentAt));
    }

    [TimedFact]
    public async Task SentMessagesAsync_PagesNewestFirstForOneQueueWithTheJobsState()
    {
        AddPurchase("o-1");
        var listener = CreateListener();
        await listener.PollOnceAsync(CT);
        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        var queueId = BridgeQueueKeys.QueueId(InMemoryBridgeBroker.Kind, "memory://out");
        var at = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);
        await using (var ctx = _fixture.CreateContext())
        {
            // Three sends sharing one time (a batch), one older, one on another queue; the newest's job row is gone.
            ctx.Set<SentMessage>().AddRange(
                new SentMessage { Id = Guid.CreateVersion7(), QueueId = queueId, SentAt = at, JobId = job.Id, MessageId = "a", TypeName = "OrderPlaced", DurationMs = 5 },
                new SentMessage { Id = Guid.CreateVersion7(), QueueId = queueId, SentAt = at, JobId = Guid.NewGuid(), MessageId = "b" },
                new SentMessage { Id = Guid.CreateVersion7(), QueueId = queueId, SentAt = at, JobId = Guid.NewGuid(), MessageId = "c" },
                new SentMessage { Id = Guid.CreateVersion7(), QueueId = queueId, SentAt = at.AddMinutes(-1), JobId = Guid.NewGuid(), MessageId = "d" },
                new SentMessage { Id = Guid.CreateVersion7(), QueueId = "0000000000000000", SentAt = at.AddMinutes(1), JobId = Guid.NewGuid(), MessageId = "other" });
            await ctx.SaveChangesAsync(CT);
        }

        await using var scope = _provider!.CreateAsyncScope();
        var query = scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>();

        var first = await query.SentMessagesAsync(queueId, before: null, limit: 2, CT);
        var second = await query.SentMessagesAsync(queueId, first.Next, limit: 2, CT);

        first.Items.Count.ShouldBe(2);
        first.Next.ShouldNotBeNull();
        second.Items.Count.ShouldBe(2);
        second.Next.ShouldBeNull();
        var all = first.Items.Concat(second.Items).ToList();

        // Newest first; the three sends of one batch in id order, which is the database's own order for a GUID.
        all.Select(x => x.MessageId).Take(3).ShouldBe(["a", "b", "c"], ignoreOrder: true);
        all[3].MessageId.ShouldBe("d");
        var known = all.Single(x => string.Equals(x.MessageId, "a", StringComparison.Ordinal));
        (known.JobState, known.SendMs, known.TypeName).ShouldBe((State.Enqueued, 5, "OrderPlaced"));
        known.JobType.ShouldNotBeNull();
        all.Single(x => string.Equals(x.MessageId, "b", StringComparison.Ordinal)).JobState.ShouldBeNull();
    }

    [TimedFact]
    public async Task RecentMessagesAsync_UnknownQueue_IsEmpty()
    {
        AddPurchase("o-1");
        await CreateListener().PollOnceAsync(CT);
        await using var scope = _provider!.CreateAsyncScope();

        var page = await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().RecentMessagesAsync("ffffffffffffffff", null, 25, CT);

        page.Items.ShouldBeEmpty();
        page.Next.ShouldBeNull();
    }

    [TimedFact]
    public async Task PollOnceAsync_EnvelopeMapper_RecordsTheVia()
    {
        AddPurchase("o-1");
        var inner = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent");
        var listener = CreateListener(x => x.Mapper = new ViaMapper(inner));

        await listener.PollOnceAsync(CT);

        var metadata = Metadata(await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT));
        metadata[BridgeMetadataKeys.SourceViaKind].GetString().ShouldBe("topic");
        metadata[BridgeMetadataKeys.SourceViaAddress].GetString().ShouldBe("topic://t");
        metadata[BridgeMetadataKeys.SourceViaMessageId].GetString().ShouldBe("env-1");
        var inbox = await _fixture.CreateContext().Set<ReceivedMessage>().AsNoTracking().SingleAsync(CT);
        inbox.Id.ShouldBe(BridgeInboxId.Create(Address, "env-1"));
    }

    [TimedFact]
    public async Task PollOnceAsync_TraceParent_JobContinuesTheSendersTrace()
    {
        AddPurchase("o-1", traceParent: "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        var listener = CreateListener();

        await listener.PollOnceAsync(CT);

        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.TraceId.ShouldBe(new Guid("4bf92f3577b34da6a3ce929d0e0e4736"));
        job.ParentSpanId.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task PollOnceAsync_TraceParentAttributeAndABrokerTraceHeader_TheSendersAttributeWins()
    {
        // The broker's own trace header (X-Ray on SQS) arrives as BridgeReceivedMessage.TraceParent; the sender's
        // traceparent attribute is the one that names the sending job's trace.
        AddPurchase(
            "o-1",
            new() { [BridgeAttributeNames.TraceParent] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01" },
            traceParent: "00-5759e988bd862e3fe1be46a994272793-53995c3f42cd8ad8-01");
        var listener = CreateListener();

        await listener.PollOnceAsync(CT);

        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.TraceId.ShouldBe(new Guid("4bf92f3577b34da6a3ce929d0e0e4736"));
    }

    [TimedTheory]
    [InlineData("garbage")]
    [InlineData("00-00000000000000000000000000000000-0000000000000000-01")]
    [InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736")]
    public async Task PollOnceAsync_MalformedTraceParent_CommitsAndRootsItsOwnTrace(string traceParent)
    {
        AddPurchase("o-1", new() { [BridgeAttributeNames.TraceParent] = traceParent });
        var listener = CreateListener();

        (await listener.PollOnceAsync(CT)).Created.ShouldBe(1);

        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.TraceId.ShouldBe(job.Id);
    }

    [TimedFact]
    public async Task PollOnceAsync_MapperSavesItself_IsRefusedAndLeftAtTheBrokerWithNoJob()
    {
        // The staging publisher only stages: a job saved without its inbox row could not be de-duplicated.
        AddPurchase("o-1");
        var listener = CreateListener(x => x.Mapper = new SavingMapper());

        var outcome = await listener.PollOnceAsync(CT);

        outcome.Unmapped.ShouldBe(1);
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(0);
        (await _fixture.CreateContext().Set<ReceivedMessage>().CountAsync(CT)).ShouldBe(0);
        (await _fixture.CreateContext().Set<ErrorOccurrence>().AsNoTracking().SingleAsync(CT)).ExceptionType.ShouldBe(typeof(InvalidOperationException).FullName);
        _broker.Count(Address).ShouldBe(1);
    }

    [TimedFact]
    public async Task PollOnceAsync_NoTraceParent_JobStartsItsOwnTrace()
    {
        AddPurchase("o-1");
        var listener = CreateListener();

        await listener.PollOnceAsync(CT);

        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        job.TraceId.ShouldBe(job.Id);
        job.ParentSpanId.ShouldBeNull();
    }

    [TimedFact]
    public async Task PollOnceAsync_RedeliveredMessage_CreatesNoSecondJob()
    {
        AddPurchase("o-1");
        var listener = CreateListener();
        _broker.DropAcknowledgements = true;
        _broker.RedeliverUnacknowledged = true;
        (await listener.PollOnceAsync(CT)).Created.ShouldBe(1);
        _broker.DropAcknowledgements = false;

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 1, Created: 0, Duplicates: 1, Unmapped: 0, Failed: 0, AcknowledgeFailures: 0));
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(1);
        _broker.Count(Address).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_StagingThrowsOnlyInTheOneAtATimeFallback_IsAnUnmappableIssueNotAFailedSave()
    {
        // The batch fails on the duplicate, and the fallback stages o-2 a second time, when the hook throws.
        var o2Calls = 0;
        AddPurchase("o-1");
        var listener = CreateListener(x => x.Metadata((message, _) =>
        {
            if (message.Body.Contains("o-2", StringComparison.Ordinal) && ++o2Calls == 2)
            {
                throw new InvalidOperationException("hook broke on retry");
            }
        }));
        _broker.DropAcknowledgements = true;
        _broker.RedeliverUnacknowledged = true;
        (await listener.PollOnceAsync(CT)).Created.ShouldBe(1);
        _broker.DropAcknowledgements = false;
        AddPurchase("o-2");

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 2, Created: 0, Duplicates: 1, Unmapped: 1, Failed: 0, AcknowledgeFailures: 0));
        (await _fixture.CreateContext().Set<ErrorOccurrence>().AsNoTracking().SingleAsync(CT)).ExceptionType.ShouldBe(typeof(InvalidOperationException).FullName);
    }

    [TimedFact]
    public async Task PollOnceAsync_EmptyWarpMessageId_DeduplicatesOnTheBrokerIdInstead()
    {
        AddPurchase("o-1", new() { [BridgeAttributeNames.WarpMessageId] = string.Empty });
        AddPurchase("o-2", new() { [BridgeAttributeNames.WarpMessageId] = string.Empty });
        var listener = CreateListener();

        var outcome = await listener.PollOnceAsync(CT);

        outcome.Created.ShouldBe(2);
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(2);
    }

    [TimedFact]
    public async Task PollOnceAsync_ReceivesWithinTheMarkInterval_WriteTheLastReceiveGaugeOnce()
    {
        // One shared Statistic row per listener: written at most once per interval, not on every receive (§6.2).
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var listener = CreateListener(time: time);
        AddPurchase("o-1");
        await listener.PollOnceAsync(CT);
        var first = await LastReceiveAsync(listener.Name);

        time.Advance(TimeSpan.FromSeconds(1));
        AddPurchase("o-2");
        await listener.PollOnceAsync(CT);
        (await LastReceiveAsync(listener.Name)).ShouldBe(first, "a receive within the interval does not write the gauge");

        time.Advance(BridgeListenerStats.LastReceiveInterval);
        AddPurchase("o-3");
        await listener.PollOnceAsync(CT);
        (await LastReceiveAsync(listener.Name)).ShouldNotBe(first);
    }

    [TimedFact]
    public async Task PollOnceAsync_BatchRetriedOneAtATime_CountsEachCommittedJobOnceOnTheEnqueuedMeter()
    {
        // The batch fails on the duplicate and is staged again one at a time: only the committed job counts.
        var queue = $"bridge-meter-{Guid.NewGuid():N}";
        var enqueued = 0;
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, "Warp", StringComparison.Ordinal) && string.Equals(instrument.Name, "warp.job.enqueued", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, "queue", StringComparison.Ordinal) && string.Equals(tag.Value as string, queue, StringComparison.Ordinal))
                {
                    Interlocked.Add(ref enqueued, (int)value);
                }
            }
        });
        meters.Start();
        AddPurchase("o-1");
        var listener = CreateListener(x => x.Queue = queue);
        _broker.DropAcknowledgements = true;
        _broker.RedeliverUnacknowledged = true;
        (await listener.PollOnceAsync(CT)).Created.ShouldBe(1);
        _broker.DropAcknowledgements = false;
        AddPurchase("o-2");
        Volatile.Write(ref enqueued, 0);

        var outcome = await listener.PollOnceAsync(CT);

        outcome.Created.ShouldBe(1);
        Volatile.Read(ref enqueued).ShouldBe(1);
    }

    [TimedFact]
    public async Task PollOnceAsync_DuplicateInBatchAlreadyInInbox_FallsBackAndCreatesOnlyTheNewJob()
    {
        AddPurchase("o-1");
        var listener = CreateListener();
        _broker.DropAcknowledgements = true;
        _broker.RedeliverUnacknowledged = true;
        (await listener.PollOnceAsync(CT)).Created.ShouldBe(1);
        _broker.DropAcknowledgements = false;
        AddPurchase("o-2");

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 2, Created: 1, Duplicates: 1, Unmapped: 0, Failed: 0, AcknowledgeFailures: 0));
        var orders = (await _fixture.CreateContext().Set<Job>().AsNoTracking().Select(x => x.Message).ToListAsync(CT))
            .Select(x => JsonSerializer.Deserialize<BridgePurchaseEvent>(x!)!.OrderId)
            .Order(StringComparer.Ordinal);
        orders.ShouldBe(["o-1", "o-2"]);
        _broker.Count(Address).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_SameWarpMessageIdTwiceInOneReceive_CreatesOneJob()
    {
        var senderJobId = Guid.NewGuid().ToString();
        AddPurchase("o-1", new() { [BridgeAttributeNames.WarpMessageId] = senderJobId });
        AddPurchase("o-1", new() { [BridgeAttributeNames.WarpMessageId] = senderJobId });
        var listener = CreateListener();

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 2, Created: 1, Duplicates: 1, Unmapped: 0, Failed: 0, AcknowledgeFailures: 0));
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(1);
        _broker.Count(Address).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_UnmappableMessage_StaysAtTheBroker()
    {
        _broker.Add(Address, "{}", new() { ["Type"] = "NobodyKnowsMe" });
        var listener = CreateListener();

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 1, Created: 0, Duplicates: 0, Unmapped: 1, Failed: 0, AcknowledgeFailures: 0));
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(0);
        (await _fixture.CreateContext().Set<ReceivedMessage>().CountAsync(CT)).ShouldBe(0);
        _broker.Count(Address).ShouldBe(1);
    }

    [TimedFact]
    public async Task PollOnceAsync_UnknownType_RecordsABridgeIssuePerQueue()
    {
        _broker.Add(Address, "{\"card\":\"4111111111111111\"}", new() { ["Type"] = "NobodyKnowsMe" }, "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        var listener = CreateListener();

        await listener.PollOnceAsync(CT);

        var occurrence = await _fixture.CreateContext().Set<ErrorOccurrence>().AsNoTracking().SingleAsync(CT);
        occurrence.Source.ShouldBe(ErrorSource.Bridge);
        occurrence.ExceptionType.ShouldBe(BridgeListenerService<TestContext>.UnmappableErrorType);
        occurrence.Culprit.ShouldBe(Address);
        occurrence.Message.ShouldBe("unknown type 'NobodyKnowsMe'");
        occurrence.TraceId.ShouldBe(new Guid("4bf92f3577b34da6a3ce929d0e0e4736"));
        AllText(occurrence).ShouldNotContain("4111");
    }

    [TimedFact]
    public async Task PollOnceAsync_UnknownTypesOnOneQueue_FoldIntoOneIssueWhoseCountGrows()
    {
        // The path the live dashboard shows: occurrences from the listener, folded by the aggregator into one issue
        // per queue whatever the type name; a later unknown type adds to its count, the name is in its latest sample.
        _broker.Add(Address, "{}", new() { ["Type"] = "NobodyKnowsMe" });
        var listener = CreateListener();
        await listener.PollOnceAsync(CT);
        await Aggregator().ExecuteAsync(CT);
        _broker.Add(Address, "{}", new() { ["Type"] = "StockRecount" });

        await listener.PollOnceAsync(CT);
        await Aggregator().ExecuteAsync(CT);

        var group = await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().SingleAsync(CT);
        group.Source.ShouldBe(ErrorSource.Bridge);
        group.Culprit.ShouldBe(Address);
        group.Count.ShouldBe(2);
        group.Title.ShouldBe("unknown type <str>");
        group.LastSample.ShouldNotBeNull().ShouldContain("unknown type 'StockRecount'");
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(0);
    }

    [TimedFact]
    public async Task PollOnceAsync_MapperThrows_RecordsItsTypeAndFramesButNotItsMessage()
    {
        _broker.Add(Address, "{\"card\":\"4111111111111111\"}", new() { ["Type"] = "PurchaseEvent" });
        var listener = CreateListener(x => x.Mapper = new ThrowingMapper());

        var outcome = await listener.PollOnceAsync(CT);

        outcome.Unmapped.ShouldBe(1);
        var occurrence = await _fixture.CreateContext().Set<ErrorOccurrence>().AsNoTracking().SingleAsync(CT);
        occurrence.Source.ShouldBe(ErrorSource.Bridge);
        occurrence.ExceptionType.ShouldBe(typeof(FormatException).FullName);
        occurrence.Culprit.ShouldBe(Address);
        occurrence.Message.ShouldBe("mapper threw FormatException");
        occurrence.Stack.ShouldNotBeNull().ShouldContain(nameof(ThrowingMapper));
        AllText(occurrence).ShouldNotContain("4111");
    }

    [TimedFact]
    public async Task PollOnceAsync_MetadataHookThrowsForOneMessage_LeavesItAsAnIssueAndCommitsTheOther()
    {
        AddPurchase("o-good");
        AddPurchase("o-bad");
        var listener = CreateListener(x => x.Metadata((message, _) =>
        {
            if (message.Body.Contains("o-bad", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("hook broke");
            }
        }));

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 2, Created: 1, Duplicates: 0, Unmapped: 1, Failed: 0, AcknowledgeFailures: 0));
        var job = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(CT);
        JsonSerializer.Deserialize<BridgePurchaseEvent>(job.Message!)!.OrderId.ShouldBe("o-good");
        _broker.Count(Address).ShouldBe(1);
        var occurrence = await _fixture.CreateContext().Set<ErrorOccurrence>().AsNoTracking().SingleAsync(CT);
        occurrence.ExceptionType.ShouldBe(typeof(InvalidOperationException).FullName);
        occurrence.Message.ShouldBe("staging the job threw InvalidOperationException");
    }

    [TimedFact]
    public async Task PollOnceAsync_EnqueueDelegateThrowsForOneMessage_LeavesItAtTheBrokerAndCommitsTheOther()
    {
        AddPurchase("o-good");
        AddPurchase("o-bad");
        var listener = CreateListener(x => x.Mapper = new ThrowingEnqueueMapper(BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent")));

        var outcome = await listener.PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 2, Created: 1, Duplicates: 0, Unmapped: 1, Failed: 0, AcknowledgeFailures: 0));
        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(1);
        (await _fixture.CreateContext().Set<ReceivedMessage>().CountAsync(CT)).ShouldBe(1);
        _broker.Count(Address).ShouldBe(1);
    }

    [TimedFact]
    public async Task PollOnceAsync_ErrorGroupingOff_RecordsNoIssue()
    {
        _broker.Add(Address, "{}", new() { ["Type"] = "NobodyKnowsMe" });
        var listener = CreateListener(warp: x => x.ErrorGroupingInterval = null);

        (await listener.PollOnceAsync(CT)).Unmapped.ShouldBe(1);

        (await _fixture.CreateContext().Set<ErrorOccurrence>().CountAsync(CT)).ShouldBe(0);
    }

    [TimedFact]
    public async Task ListAsync_AfterAReceive_ShowsTheQueueWithItsListenerCountsAndWait()
    {
        var before = DateTime.UtcNow.AddSeconds(-1);
        var senderJobId = Guid.NewGuid().ToString();
        var sentAt = DateTime.UtcNow.AddSeconds(-20);
        AddPurchase("o-1", new() { [BridgeAttributeNames.WarpMessageId] = senderJobId }, sentAt: sentAt);
        AddPurchase("o-1", new() { [BridgeAttributeNames.WarpMessageId] = senderJobId }, sentAt: sentAt);
        AddPurchase("o-2", sentAt: sentAt);
        _broker.Add(Address, "{}", new() { ["Type"] = "NobodyKnowsMe" });
        var listener = CreateListener();
        await listener.PollOnceAsync(CT);

        await using var scope = _provider!.CreateAsyncScope();
        var queues = await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().ListAsync(24, CT);

        var queue = queues.ShouldHaveSingleItem();
        (queue.Kind, queue.Address, queue.SentTo).ShouldBe((InMemoryBridgeBroker.Kind, Address, false));
        (queue.Stats.Received, queue.Stats.Duplicates, queue.Stats.Unmapped, queue.Stats.ReceiveFailures).ShouldBe((2L, 1L, 1L, 0L));
        queue.Stats.WaitP50Ms.ShouldBe(30000);   // a 20 s wait falls in the 30 000 ms rung
        var row = queue.Listeners.ShouldHaveSingleItem();
        (row.Name, row.Queue).ShouldBe((listener.Name, WarpQueue));
        row.LastReceiveAt.ShouldNotBeNull().ShouldBeGreaterThan(before);
        row.LastErrorAt.ShouldBeNull();
        row.State.ShouldBe(BridgeListenerStates.Stopped);   // no server runs it in this test
    }

    [TimedFact]
    public async Task GetAsync_AfterAReceive_ReturnsTheSeriesAndTheWarpQueue()
    {
        AddPurchase("o-1");
        var listener = CreateListener();
        await listener.PollOnceAsync(CT);

        await using var scope = _provider!.CreateAsyncScope();
        var detail = await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().GetAsync(BridgeQueueKeys.QueueId(InMemoryBridgeBroker.Kind, Address), 1, CT);

        detail.ShouldNotBeNull();
        detail.Points.Sum(x => x.Received).ShouldBe(1);
        detail.Points.ShouldAllBe(x => x.Minutes > 0);
        detail.WarpQueues.ShouldHaveSingleItem().Queue.ShouldBe(WarpQueue);
    }

    [TimedFact]
    public async Task GetAsync_AnotherQueuesCounts_AreNotItsOwn()
    {
        AddPurchase("o-1");
        var listener = CreateListener();
        await listener.PollOnceAsync(CT);
        var ctx = _fixture.CreateContext();
        var tier = BridgeQueueKeys.TierSuffix(DateTime.UtcNow, new WarpConfiguration().FineResolutionMinutes);
        ctx.Set<Counter>().Add(BridgeQueueKeys.Count(BridgeQueueKeys.QueueId(InMemoryBridgeBroker.Kind, "memory://other"), BridgeQueueKeys.Received, 7, tier));
        await ctx.SaveChangesAsync(CT);

        await using var scope = _provider!.CreateAsyncScope();
        var detail = await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().GetAsync(BridgeQueueKeys.QueueId(InMemoryBridgeBroker.Kind, Address), 1, CT);

        detail.ShouldNotBeNull();
        detail.Queue.Stats.Received.ShouldBe(1);
        detail.Points.Sum(x => x.Received).ShouldBe(1);
    }

    [TimedTheory]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(100_000, 3)]
    public async Task RecentMessagesAsync_PageSizeOutOfRange_IsClampedToOneToTheMaximum(int limit, int expected)
    {
        AddPurchase("o-1");
        AddPurchase("o-2");
        AddPurchase("o-3");
        await CreateListener().PollOnceAsync(CT);

        await using var scope = _provider!.CreateAsyncScope();
        var page = await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().RecentMessagesAsync(BridgeQueueKeys.QueueId(InMemoryBridgeBroker.Kind, Address), null, limit, CT);

        page.Items.Count.ShouldBe(expected);
    }

    [TimedFact]
    public async Task RecentMessagesAsync_GarbageCursor_ReadsTheFirstPage()
    {
        AddPurchase("o-1");
        await CreateListener().PollOnceAsync(CT);

        await using var scope = _provider!.CreateAsyncScope();
        var page = await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().RecentMessagesAsync(BridgeQueueKeys.QueueId(InMemoryBridgeBroker.Kind, Address), "not-a-cursor", 25, CT);

        page.Items.ShouldHaveSingleItem();
    }

    [TimedTheory]
    [InlineData(0, 1)]
    [InlineData(100_000, 168)]
    public async Task GetAsync_WindowOutOfRange_IsClampedToOneHourToAWeek(int hours, int expectedHours)
    {
        AddPurchase("o-1");
        await CreateListener().PollOnceAsync(CT);

        await using var scope = _provider!.CreateAsyncScope();
        var detail = await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().GetAsync(BridgeQueueKeys.QueueId(InMemoryBridgeBroker.Kind, Address), hours, CT);

        detail.ShouldNotBeNull();
        (detail.To - detail.From).ShouldBe(TimeSpan.FromHours(expectedHours));
    }

    [TimedFact]
    public async Task GetAsync_UnknownId_IsNull()
    {
        CreateListener();
        await using var scope = _provider!.CreateAsyncScope();

        (await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().GetAsync("nope", 24, CT)).ShouldBeNull();
    }

    [TimedFact]
    public async Task ListAsync_SendCountersFromAnotherProcess_ShowTheTargetQueue()
    {
        const string target = "memory://partner";
        var id = BridgeQueueKeys.QueueId(InMemoryBridgeBroker.Kind, target);
        var tier = BridgeQueueKeys.TierSuffix(DateTime.UtcNow, 5);
        await using (var ctx = _fixture.CreateContext())
        {
            ctx.Set<Counter>().AddRange(
                BridgeQueueKeys.Count(id, BridgeQueueKeys.Sent, 3, tier),
                BridgeQueueKeys.Count(id, BridgeQueueKeys.SendFailed, 1, tier),
                BridgeQueueKeys.Sample(id, BridgeQueueKeys.SendHistogram, 40, tier));
            await ctx.SaveChangesAsync(CT);
            await BridgeListenerStats.MarkAsync(ctx, BridgeListenerStats.SendIdentity(InMemoryBridgeBroker.Kind, target), DateTime.UtcNow, CT);
        }

        await using var dashboard = CreateServices(addListener: false);
        await using var scope = dashboard.CreateAsyncScope();
        var queues = await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().ListAsync(24, CT);

        var queue = queues.ShouldHaveSingleItem();
        (queue.Address, queue.SentTo, queue.Listeners.Count).ShouldBe((target, true, 0));
        (queue.Stats.Sent, queue.Stats.SendFailures, queue.Stats.SendP50Ms).ShouldBe((3L, 1L, (double?)50));
    }

    [TimedTheory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public async Task ListAsync_DashboardOnlyProcess_ForgetsAListenerNotSeenForTheForgetWindow(int hoursPastTheWindow, bool listed)
    {
        // An identity a server re-marks hourly; one unseen for longer than ForgetAfter is a listener that was removed.
        var listener = CreateListener();
        await listener.RegisterAsync();
        var seen = new DateTimeOffset(DateTime.UtcNow - BridgeListenerStates.ForgetAfter - TimeSpan.FromHours(hoursPastTheWindow)).ToUnixTimeMilliseconds();
        await _fixture.CreateContext().Set<Statistic>()
            .Where(x => x.Key.StartsWith(BridgeListenerStats.IdentityPrefix))
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.Value, seen), CT);
        await using var dashboard = CreateServices(addListener: false);
        await using var scope = dashboard.CreateAsyncScope();
        var query = scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>();

        var has = await query.HasQueuesAsync(CT);
        var queues = await query.ListAsync(24, CT);

        has.ShouldBe(listed);
        queues.Count.ShouldBe(listed ? 1 : 0);
    }

    [TimedFact]
    public async Task ListAsync_DashboardOnlyProcess_ListsTheListenerAServerRegistered()
    {
        var listener = CreateListener();
        await listener.RegisterAsync();
        await using var dashboard = CreateServices(addListener: false);
        await using var scope = dashboard.CreateAsyncScope();
        var query = scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>();

        var has = await query.HasQueuesAsync(CT);
        var queues = await query.ListAsync(24, CT);

        has.ShouldBeTrue();
        var row = queues.ShouldHaveSingleItem().Listeners.ShouldHaveSingleItem();
        (row.Name, row.Kind, row.Address, row.Queue).ShouldBe((listener.Name, InMemoryBridgeBroker.Kind, Address, WarpQueue));
        row.LastSeenAt.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task GetTopology_DashboardOnlyProcess_DrawsTheQueueAServerListensOn()
    {
        AddPurchase("o-1");
        var listener = CreateListener();
        await listener.RegisterAsync();
        await listener.PollOnceAsync(CT);
        await using var dashboard = CreateServices(addListener: false);
        await using var scope = dashboard.CreateAsyncScope();

        // An explicit window: a preset ends at "now" rounded down to 30 s, which can leave out a job created just now.
        var window = new TopologyQuery { From = DateTime.UtcNow.AddMinutes(-5), To = DateTime.UtcNow.AddMinutes(1) };
        var graph = await scope.ServiceProvider.GetRequiredService<ITopologyQueryService>().GetTopology(window, CT);

        var queue = graph.Nodes.Where(x => string.Equals(x.Kind, TopologyNodeKinds.BrokerSource, StringComparison.Ordinal)).ShouldHaveSingleItem();
        (queue.Name, queue.FullName).ShouldBe((listener.Name, Address));
        var edge = graph.Edges.Where(x => string.Equals(x.Kind, TopologyEdgeKinds.Received, StringComparison.Ordinal)).ShouldHaveSingleItem();
        edge.Source.ShouldBe(queue.Id);
        edge.Target.ShouldEndWith(BridgeListenerJobType.NameOf(typeof(BridgePurchaseEvent)));
    }

    [TimedFact]
    public async Task GetTopology_DashboardOnlyProcess_ForgetsAListenerJobTypeNotSeenForTheForgetWindow()
    {
        // A listener re-marks its job types hourly; one gone longer than the Bridges page's forget window draws no edge.
        AddPurchase("o-1");
        var listener = CreateListener();
        await listener.RegisterAsync();
        await listener.PollOnceAsync(CT);
        var stale = new DateTimeOffset(DateTime.UtcNow - BridgeListenerStates.ForgetAfter - TimeSpan.FromHours(1)).ToUnixTimeMilliseconds();
        await _fixture.CreateContext().Set<Statistic>()
            .Where(x => x.Key.StartsWith(BridgeListenerStats.JobTypePrefix))
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.Value, stale), CT);
        await using var dashboard = CreateServices(addListener: false);
        await using var scope = dashboard.CreateAsyncScope();

        var window = new TopologyQuery { From = DateTime.UtcNow.AddMinutes(-5), To = DateTime.UtcNow.AddMinutes(1) };
        var graph = await scope.ServiceProvider.GetRequiredService<ITopologyQueryService>().GetTopology(window, CT);

        graph.Edges.ShouldNotContain(x => string.Equals(x.Kind, TopologyEdgeKinds.Received, StringComparison.Ordinal));
    }

    [TimedFact]
    public async Task PollDepthAsync_BrokerReportsDepth_TheQueueShowsIt()
    {
        _broker.Depth = new BridgeQueueDepth(42, InFlight: 3, OldestMessageAge: TimeSpan.FromSeconds(90));
        var listener = CreateListener();

        await listener.PollDepthAsync(CT);

        await using var scope = _provider!.CreateAsyncScope();
        var depth = (await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().ListAsync(1, CT)).ShouldHaveSingleItem().Depth.ShouldNotBeNull();
        (depth.Messages, depth.InFlight, depth.OldestMessageAgeMs).ShouldBe((42L, (long?)3, (double?)90_000));
    }

    [TimedFact]
    public async Task PollDepthAsync_NewerReading_OverwritesTheOlder()
    {
        _broker.Depth = new BridgeQueueDepth(42, null, null);
        var listener = CreateListener();
        await listener.PollDepthAsync(CT);
        _broker.Depth = new BridgeQueueDepth(7, null, null);

        await listener.PollDepthAsync(CT);

        await using var scope = _provider!.CreateAsyncScope();
        var depth = (await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().ListAsync(1, CT)).ShouldHaveSingleItem().Depth.ShouldNotBeNull();
        (depth.Messages, depth.InFlight).ShouldBe((7L, (long?)null));
    }

    [TimedFact]
    public async Task PollDepthAsync_BrokerWithoutDepth_PageHasNoDepth()
    {
        var listener = CreateListener();

        await listener.PollDepthAsync(CT);

        await using var scope = _provider!.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().ListAsync(1, CT)).ShouldHaveSingleItem().Depth.ShouldBeNull();
        (await _fixture.CreateContext().Set<Statistic>().CountAsync(x => x.Key.StartsWith(BridgeListenerStats.GaugePrefix + "depth"), CT)).ShouldBe(0);
        _broker.DepthReads.ShouldBe(1);
    }

    [TimedFact]
    public async Task ExecuteAsync_ReceiveThrowsThenRecovers_RecordsTheFailureCommitsTheMessageAndStopsOnCancel()
    {
        AddPurchase("o-1");
        _broker.ReceiveException = new InvalidOperationException("throttled");
        _broker.ReceiveFailuresLeft = 1;
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var listener = CreateListener(x => x.ErrorDelay = TimeSpan.FromSeconds(1), time: time);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CT);

        // On its own thread: an in-memory receive completes synchronously, so the loop never yields. The error delay runs
        // on the fake clock, which is moved on until the receive after the failure commits the message.
        var run = Task.Run(() => listener.InvokeExecuteAsync(cts.Token), CT);
        var committed = false;
        for (var i = 0; i < 500 && !committed; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(10));
            committed = await _broker.Acknowledged.WaitAsync(TimeSpan.FromMilliseconds(10), CT);
        }

        committed.ShouldBeTrue("the receive after the failure commits the message");

        // Past the depth interval: a broker that reported no depth must still not be asked again.
        time.Advance(BridgeListenerStats.DepthInterval * 2);
        var callsAfterCommit = _broker.ReceiveCalls;
        while (_broker.ReceiveCalls < callsAfterCommit + 2)
        {
            await Task.Yield();
        }

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), CT);

        (await _fixture.CreateContext().Set<Job>().CountAsync(CT)).ShouldBe(1);
        _broker.Count(Address).ShouldBe(0);
        var counters = await _fixture.CreateContext().Set<Counter>().AsNoTracking().Select(x => x.Key).ToListAsync(CT);
        counters.ShouldContain(x => x.Contains(BridgeQueueKeys.ReceiveFailed, StringComparison.Ordinal));
        (await _fixture.CreateContext().Set<Statistic>().AsNoTracking().AnyAsync(x => x.Key == BridgeListenerStats.LastError(listener.Name), CT)).ShouldBeTrue();
        _broker.DepthReads.ShouldBe(1, "a broker without depth is asked once, not on every pass of the loop");
    }

    [TimedFact]
    public async Task ExecuteAsync_PastTheDepthAndRegistrationIntervals_ReadsTheDepthAgainAndRegistersAgain()
    {
        _broker.Depth = new BridgeQueueDepth(4, null, null);
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var listener = CreateListener(time: time);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CT);
        var run = Task.Run(() => listener.InvokeExecuteAsync(cts.Token), CT);
        await WarpTestServer.WaitUntil("the first depth read and registration", async () => _broker.DepthReads == 1 && await IdentityRowsAsync() > 0, TimeSpan.FromSeconds(5), CT);
        await _fixture.CreateContext().Set<Statistic>().Where(x => x.Key.StartsWith(BridgeListenerStats.IdentityPrefix)).ExecuteDeleteAsync(CT);

        time.Advance(BridgeListenerStats.RegistrationInterval);

        await WarpTestServer.WaitUntil("a second depth read and a new registration", async () => _broker.DepthReads >= 2 && await IdentityRowsAsync() > 0, TimeSpan.FromSeconds(5), CT);
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), CT);
        _broker.DepthReads.ShouldBeGreaterThanOrEqualTo(2);
        (await IdentityRowsAsync()).ShouldBeGreaterThan(0);
    }

    [TimedFact]
    public async Task ExecuteAsync_CancelledDuringAReceive_StopsWithoutRecordingAFailure()
    {
        // A shutdown in the middle of a long poll is not a failed receive: no last-error mark, no failure count.
        _broker.LongPoll = true;
        var listener = CreateListener();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CT);
        var run = Task.Run(() => listener.InvokeExecuteAsync(cts.Token), CT);
        while (_broker.ReceiveCalls < 1)
        {
            await Task.Yield();
        }

        await cts.CancelAsync();

        await run.WaitAsync(TimeSpan.FromSeconds(5), CT);
        (await _fixture.CreateContext().Set<Statistic>().AnyAsync(x => x.Key == BridgeListenerStats.LastError(listener.Name), CT)).ShouldBeFalse();
        (await _fixture.CreateContext().Set<Counter>().AnyAsync(x => x.Key.Contains(BridgeQueueKeys.ReceiveFailed), CT)).ShouldBeFalse();
    }

    [TimedFact]
    public async Task ExecuteAsync_CancelledWhileWaitingOutAFailure_Stops()
    {
        _broker.ReceiveException = new InvalidOperationException("throttled");
        var listener = CreateListener(x => x.ErrorDelay = TimeSpan.FromHours(1));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CT);

        var run = Task.Run(() => listener.InvokeExecuteAsync(cts.Token), CT);
        while (_broker.ReceiveCalls < 1)
        {
            await Task.Yield();
        }

        await cts.CancelAsync();

        await run.WaitAsync(TimeSpan.FromSeconds(5), CT);
        _broker.ReceiveCalls.ShouldBe(1);
    }

    [TimedFact]
    public async Task PollDepthAsync_BrokerThrows_DoesNotThrow()
    {
        _broker.DepthException = new InvalidOperationException("access denied");
        var listener = CreateListener();

        await listener.PollDepthAsync(CT);

        await using var scope = _provider!.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().ListAsync(1, CT)).ShouldHaveSingleItem().Depth.ShouldBeNull();
    }

    [TimedFact]
    public async Task HasQueuesAsync_DashboardOnlyProcessAndNoBridgeEver_IsFalse()
    {
        await using var dashboard = CreateServices(addListener: false);
        await using var scope = dashboard.CreateAsyncScope();

        (await scope.ServiceProvider.GetRequiredService<IBridgeQueueQueryService>().HasQueuesAsync(CT)).ShouldBeFalse();
    }

    [TimedFact]
    public async Task MarkAsync_OnlyMovesTheGaugeForward()
    {
        var key = BridgeListenerStats.LastReceive("l");
        var later = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        await using (var ctx = _fixture.CreateContext())
        {
            await BridgeListenerStats.MarkAsync(ctx, key, later, CT);
        }

        await using (var ctx = _fixture.CreateContext())
        {
            await BridgeListenerStats.MarkAsync(ctx, key, later.AddMinutes(-5), CT);
        }

        var stored = await _fixture.CreateContext().Set<Statistic>().AsNoTracking().SingleAsync(x => x.Key == key, CT);
        BridgeListenerStats.ToTime(stored.Value).ShouldBe(later);
    }

    private async Task<int> IdentityRowsAsync() =>
        await _fixture.CreateContext().Set<Statistic>().CountAsync(x => x.Key.StartsWith(BridgeListenerStats.IdentityPrefix), CT);

    private async Task<long?> LastReceiveAsync(string listener) =>
        await _fixture.CreateContext().Set<Statistic>().AsNoTracking()
            .Where(x => x.Key == BridgeListenerStats.LastReceive(listener))
            .Select(x => (long?)x.Value)
            .SingleOrDefaultAsync(CT);

    private static string AllText(ErrorOccurrence occurrence) =>
        string.Join('\n', occurrence.ExceptionType, occurrence.Message, occurrence.Stack, occurrence.Culprit);

    private static Dictionary<string, JsonElement> Metadata(Job job)
    {
        job.Metadata.ShouldNotBeNull();

        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(job.Metadata)!;
    }

    private string AddPurchase(string orderId, Dictionary<string, string>? extraAttributes = null, string? traceParent = null, DateTime? sentAt = null)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal) { ["Type"] = "PurchaseEvent" };
        foreach (var (name, value) in extraAttributes ?? [])
        {
            attributes[name] = value;
        }

        // camelCase, as a non-.NET sender would write it.
        return _broker.Add(Address, $"{{\"orderId\":\"{orderId}\",\"amount\":12.5}}", attributes, traceParent, sentAt);
    }

    private ErrorGroupAggregator<TestContext> Aggregator() =>
        new(
            new TestServerContext(_fixture.CreateContext()),
            Options.Create(new WarpServerConfiguration { CaptureErrorSamples = true }),
            TimeProvider.System,
            TestNotifiers.EmptyDispatcher(),
            new ClientIssueAdmissions(),
            NullLogger<ErrorGroupAggregator<TestContext>>.Instance);

    private BridgeListenerService<TestContext> CreateListener(Action<BridgeListenerOptions>? configure = null, Action<WarpConfiguration>? warp = null, TimeProvider? time = null)
    {
        _provider = CreateServices(addListener: true, configure, warp, time);

        return _provider.GetServices<WarpBackgroundService>()
            .OfType<BridgeListenerService<TestContext>>()
            .Single();
    }

    // addListener: false is a dashboard-only process: AddWarp with a provider, no listener registered.
    private ServiceProvider CreateServices(bool addListener, Action<BridgeListenerOptions>? configure = null, Action<WarpConfiguration>? warp = null, TimeProvider? time = null)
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
        services.AddKeyedSingleton<IBridgeBroker>(InMemoryBridgeBroker.Kind, _broker);

        // What a server registers: the listener's own context, built here, never resolved as TestContext.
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

        if (time is not null)
        {
            services.AddSingleton(time);
        }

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

            warp?.Invoke(opt);
            var options = new BridgeListenerOptions(Address)
            {
                Queue = WarpQueue,
                Mapper = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent"),
            };
            configure?.Invoke(options);
            if (addListener)
            {
                opt.AddBridgeListener(InMemoryBridgeBroker.Kind, options);
            }
        });

        // After AddWarp, so this registration is the one resolved. The host's context counts its resolutions: the listener must never resolve it (§2.14).
        services.Replace(ServiceDescriptor.Scoped(sp =>
        {
            Interlocked.Increment(ref _hostContextResolutions);

            return new TestContext(sp.GetRequiredService<DbContextOptions<TestContext>>());
        }));

        return services.BuildServiceProvider(validateScopes: true);
    }

    // A mapper that breaks its contract and throws, with the body in the exception's message.
    private sealed class ThrowingMapper : IBridgeMessageMapper
    {
        public BridgeMapResult Map(BridgeInboundMessage message) => throw new FormatException($"cannot read {message.Body}");
    }

    // Saves through the publisher it is handed, which a bridge mapper must not do.
    private sealed class SavingMapper : IBridgeMessageMapper
    {
        public BridgeMapResult Map(BridgeInboundMessage message) =>
            BridgeMapResult.Mapped(message, "PurchaseEvent", async (publisher, parameters) =>
            {
                var id = await publisher.Enqueue(new BridgePurchaseEvent { OrderId = "o-1" }, parameters);
                await publisher.SaveChangesAsync();

                return id;
            });
    }

    // Maps as inner does, but the job of an "o-bad" message throws when it is staged.
    private sealed class ThrowingEnqueueMapper(IBridgeMessageMapper inner) : IBridgeMessageMapper
    {
        public BridgeMapResult Map(BridgeInboundMessage message)
        {
            var result = inner.Map(message);
            if (!message.Body.Contains("o-bad", StringComparison.Ordinal))
            {
                return result;
            }

            return BridgeMapResult.Mapped(result.Message!, result.TypeName!, (_, _) => throw new FormatException("cannot stage"));
        }
    }

    // An envelope mapper stand-in: unwraps nothing, but reports a via and its own de-duplication key, as SNS does.
    private sealed class ViaMapper(IBridgeMessageMapper inner) : IBridgeMessageMapper
    {
        public BridgeMapResult Map(BridgeInboundMessage message) =>
            inner.Map(new BridgeInboundMessage(message.MessageId, message.Body, message.Attributes, "env-1", new BridgeVia("topic", "topic://t", "env-1")));
    }
}
