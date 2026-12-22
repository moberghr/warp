using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Logging;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Core;

/// <summary>
/// NoDb pins of what <see cref="Publisher{TContext}"/> and <see cref="BatchPublisher{TContext}"/> stage and
/// emit: the Created <see cref="JobLog"/> rows, the <c>warp.job.enqueued</c> meter tags, the producer-span
/// tags, trace propagation and the constructor guards. Staging needs no database, so these run on the EF
/// Core in-memory provider. Meter and span listeners are process-wide: each test filters on its own queue
/// or job id.
/// </summary>
[Trait("Category", "NoDb")]
public sealed class PublisherContractTests
{
    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public void Publisher_ContextWithoutTheWarpModel_Throws()
    {
        using var ctx = new BareContext(InMemory<BareContext>());

        Should.Throw<InvalidOperationException>(() => new Publisher<BareContext>(ctx, Options.Create(new WarpConfiguration()), TimeProvider.System, EmptyProvider(), TestTasks.NullTransport, new ServerTaskSignals<BareContext>()));
    }

    [TimedFact]
    public void BatchPublisher_ContextWithoutTheWarpModel_Throws()
    {
        using var ctx = new BareContext(InMemory<BareContext>());

        Should.Throw<InvalidOperationException>(() => new BatchPublisher<BareContext>(ctx, Options.Create(new WarpConfiguration()), TimeProvider.System, EmptyProvider(), TestTasks.NullTransport, new ServerTaskSignals<BareContext>()));
    }

    [TimedFact]
    public void Publisher_ConventionRetypesAWarpColumn_Throws()
    {
        using var ctx = new FinalizingConventionContext(RetypedOptions());

        Should.Throw<InvalidOperationException>(() => new Publisher<FinalizingConventionContext>(ctx, Options.Create(new WarpConfiguration()), TimeProvider.System, EmptyProvider(), TestTasks.NullTransport, new ServerTaskSignals<FinalizingConventionContext>()))
            .Message.ShouldContain("Job.Kind");
    }

    [TimedFact]
    public void BatchPublisher_ConventionRetypesAWarpColumn_Throws()
    {
        using var ctx = new FinalizingConventionContext(RetypedOptions());

        Should.Throw<InvalidOperationException>(() => new BatchPublisher<FinalizingConventionContext>(ctx, Options.Create(new WarpConfiguration()), TimeProvider.System, EmptyProvider(), TestTasks.NullTransport, new ServerTaskSignals<FinalizingConventionContext>()))
            .Message.ShouldContain("Job.Kind");
    }

    [TimedFact]
    public async Task Enqueue_ExplicitQueue_StagesACreatedInformationLogNamingTheQueue()
    {
        await using var ctx = NewContext();
        var publisher = NewPublisher(ctx);

        var id = await publisher.Enqueue(new UnitRequest(), "critical");

        var log = Staged<JobLog>(ctx).ShouldHaveSingleItem();
        log.JobId.ShouldBe(id);
        log.EventType.ShouldBe("Created");
        log.Level.ShouldBe("Information");
        log.Message.ShouldBe("Job created in queue \"critical\"");
    }

    [TimedFact]
    public async Task Enqueue_UniqueQueue_RecordsOneEnqueuedJobTaggedWithQueueAndKind()
    {
        var queue = UniqueQueue();
        await using var ctx = NewContext();
        var publisher = NewPublisher(ctx);
        using var meter = new EnqueuedMeter(queue);

        await publisher.Enqueue(new UnitRequest(), queue);

        meter.Measurements.ShouldBe([(1L, "job")]);
    }

    [TimedFact]
    public async Task Publish_UniqueQueue_RecordsOneEnqueuedMessageTaggedWithQueueAndKind()
    {
        var queue = UniqueQueue();
        await using var ctx = NewContext();
        var publisher = NewPublisher(ctx, new WarpConfiguration { DefaultQueue = queue });
        using var meter = new EnqueuedMeter(queue);

        await publisher.Publish(new SingleHandlerMessage());

        meter.Measurements.ShouldBe([(1L, "message")]);
    }

    [TimedFact]
    public async Task StartNew_ThreeItems_RecordsThreeJobsAndOneBatchTaggedWithQueueAndKind()
    {
        var queue = UniqueQueue();
        await using var ctx = NewContext();
        var publisher = NewBatchPublisher(ctx);
        using var meter = new EnqueuedMeter(queue);

        await publisher.StartNew([new UnitRequest(), new UnitRequest(), new UnitRequest()], queue: queue);

        meter.Measurements.ShouldBe([(3L, "job"), (1L, "batch")]);
    }

    [TimedFact]
    public async Task Schedule_WithListener_TagsTheProducerSpanWithTheJob()
    {
        await using var ctx = NewContext();
        var publisher = NewPublisher(ctx);
        using var harness = new ActivityListenerHarness();

        var id = await publisher.Schedule(new UnitRequest(), DateTime.UtcNow.AddMinutes(5));

        var job = Staged<Job>(ctx).ShouldHaveSingleItem();
        var span = harness.Captured.ShouldHaveSingleItem();
        span.GetTagItem("messaging.message.id").ShouldBe(id.ToString());
        span.GetTagItem("messaging.message.conversation_id").ShouldBe(job.TraceId.ToString());
        span.GetTagItem("warp.job.kind").ShouldBe("Job");
        span.GetTagItem("warp.job.type").ShouldBe(typeof(UnitRequest).FullName);
        span.GetTagItem("warp.job.scheduled").ShouldBe(true);
    }

    [TimedFact]
    public async Task Publish_WithListener_TagsTheProducerSpanWithTheMessage()
    {
        await using var ctx = NewContext();
        var publisher = NewPublisher(ctx);
        using var harness = new ActivityListenerHarness();

        var id = await publisher.Publish(new SingleHandlerMessage());

        var message = Staged<Job>(ctx).ShouldHaveSingleItem();
        var span = harness.Captured.ShouldHaveSingleItem();
        span.GetTagItem("messaging.message.id").ShouldBe(id.ToString());
        span.GetTagItem("messaging.message.conversation_id").ShouldBe(message.TraceId.ToString());
        span.GetTagItem("warp.job.kind").ShouldBe("Message");
        span.GetTagItem("warp.job.type").ShouldBe(typeof(SingleHandlerMessage).FullName);
    }

    [TimedFact]
    public async Task StartNew_WithListener_TagsTheProducerSpanWithTheBatch()
    {
        await using var ctx = NewContext();
        var publisher = NewBatchPublisher(ctx);
        using var harness = new ActivityListenerHarness();

        var id = await publisher.StartNew([new UnitRequest(), new UnitRequest()], name: "Acme.Reconcile");

        var batch = Staged<Job>(ctx).Single(x => x.Id == id);
        var span = harness.Captured.ShouldHaveSingleItem();
        span.GetTagItem("messaging.message.id").ShouldBe(id.ToString());
        span.GetTagItem("messaging.message.conversation_id").ShouldBe(batch.TraceId.ToString());
        span.GetTagItem("messaging.batch.message_count").ShouldBe(2);
        span.GetTagItem("warp.job.kind").ShouldBe("Batch");
        span.GetTagItem("warp.job.type").ShouldBe("Acme.Reconcile");
    }

    [TimedFact]
    public async Task Enqueue_InsideACallerActivity_TakesTheCallersTraceId()
    {
        await using var ctx = NewContext();
        var publisher = NewPublisher(ctx);
        using var caller = new Activity("caller").Start();

        await publisher.Enqueue(new UnitRequest());

        Staged<Job>(ctx).ShouldHaveSingleItem().TraceId.ShouldBe(new Guid(caller.TraceId.ToHexString()));
    }

    [TimedFact]
    public async Task Publish_InsideACallerActivity_TakesTheCallersTraceId()
    {
        await using var ctx = NewContext();
        var publisher = NewPublisher(ctx);
        using var caller = new Activity("caller").Start();

        await publisher.Publish(new SingleHandlerMessage());

        Staged<Job>(ctx).ShouldHaveSingleItem().TraceId.ShouldBe(new Guid(caller.TraceId.ToHexString()));
    }

    [TimedFact]
    public async Task StartNew_InsideACallerActivity_TakesTheCallersTraceIdForBatchAndItems()
    {
        await using var ctx = NewContext();
        var publisher = NewBatchPublisher(ctx);
        using var caller = new Activity("caller").Start();

        await publisher.StartNew([new UnitRequest(), new UnitRequest()]);

        Staged<Job>(ctx).Select(x => x.TraceId).Distinct().ShouldBe([new Guid(caller.TraceId.ToHexString())]);
    }

    [TimedFact]
    public async Task StartNew_InsideAHandler_TakesTheHandlersTraceAndSpawnedBy()
    {
        await using var ctx = NewContext();
        var publisher = NewBatchPublisher(ctx);
        var handler = new JobExecutionInfo { JobId = Guid.NewGuid(), TraceId = Guid.NewGuid() };
        JobExecutionContext.Current = handler;

        try
        {
            await publisher.StartNew([new UnitRequest(), new UnitRequest()]);
        }
        finally
        {
            JobExecutionContext.Current = null;
        }

        Staged<Job>(ctx).Select(x => (x.TraceId, x.SpawnedByJobId)).Distinct().ShouldBe([(handler.TraceId, handler.JobId)]);
    }

    [TimedFact]
    public async Task ContinueBatchWith_ParentTrackedWithAnUnsavedTraceChange_TakesTheTrackedTraceId()
    {
        // The parent was saved, then its trace changed in this context without a save: the tracked
        // value wins over the stored one.
        await using var ctx = NewContext();
        var parent = new Job { Id = Guid.NewGuid(), Kind = JobKind.Batch, CurrentState = State.Processing, TraceId = Guid.NewGuid(), Queue = "default" };
        ctx.Set<Job>().Add(parent);
        await ctx.SaveChangesAsync(Ct);
        var tracked = Guid.NewGuid();
        parent.TraceId = tracked;
        var publisher = NewBatchPublisher(ctx);

        var id = await publisher.ContinueBatchWith([new UnitRequest()], parent.Id);

        Staged<Job>(ctx).Single(x => x.Id == id).TraceId.ShouldBe(tracked);
    }

    [TimedFact]
    public async Task ContinueBatchWith_Parent_StagesAnAwaitingBatch()
    {
        await using var ctx = NewContext();
        var publisher = NewBatchPublisher(ctx);

        var id = await publisher.ContinueBatchWith([new UnitRequest()], Guid.NewGuid());

        Staged<Job>(ctx).Single(x => x.Id == id).CurrentState.ShouldBe(State.Awaiting);
    }

    [TimedFact]
    public async Task StartNew_NoMetadata_StagesItemsWithoutMetadata()
    {
        await using var ctx = NewContext();
        var publisher = NewBatchPublisher(ctx);

        await publisher.StartNew([new UnitRequest()]);

        Staged<Job>(ctx).ShouldAllBe(x => x.Metadata == null);
    }

    [TimedFact]
    public async Task StartNew_NoQueue_UsesTheConfiguredDefaultQueue()
    {
        await using var ctx = NewContext();
        var publisher = NewBatchPublisher(ctx, new WarpConfiguration { DefaultQueue = "reports" });

        await publisher.StartNew([new UnitRequest()]);

        Staged<Job>(ctx).Select(x => x.Queue).Distinct().ShouldBe(["reports"]);
    }

    [TimedFact]
    public async Task StartNew_NoQueueAndNoConfiguredDefault_UsesTheDefaultQueue()
    {
        await using var ctx = NewContext();
        var publisher = NewBatchPublisher(ctx, new WarpConfiguration { DefaultQueue = null! });

        await publisher.StartNew([new UnitRequest()]);

        Staged<Job>(ctx).Select(x => x.Queue).Distinct().ShouldBe(["default"]);
    }

    [TimedFact]
    public async Task StartNew_EmptyList_ThrowsNamingTheList()
    {
        await using var ctx = NewContext();
        var publisher = NewBatchPublisher(ctx);

        var ex = await Should.ThrowAsync<ArgumentException>(() => publisher.StartNew(new List<UnitRequest>()));

        ex.ParamName.ShouldBe("batchJobMessages");
    }

    [TimedFact]
    public async Task StartNew_TwoItemsInAQueue_StagesACreatedInformationLogPerItemAndForTheBatch()
    {
        await using var ctx = NewContext();
        var publisher = NewBatchPublisher(ctx);

        var id = await publisher.StartNew([new UnitRequest(), new UnitRequest()], queue: "critical");

        var itemIds = Staged<Job>(ctx).Where(x => x.Id != id).Select(x => x.Id).ToList();
        var logs = Staged<JobLog>(ctx);
        logs.Count.ShouldBe(3);
        logs.ShouldAllBe(x => x.EventType == "Created" && x.Level == "Information");
        logs.Single(x => x.JobId == id).Message.ShouldBe("Batch job created in queue \"critical\"");
        logs.Where(x => x.JobId != id).Select(x => x.JobId).Order().ShouldBe(itemIds.Order());
        logs.Where(x => x.JobId != id).ShouldAllBe(x => x.Message == "Job created in queue \"critical\"");
    }

    [TimedFact]
    public async Task StartNew_TwoItemsInAQueue_ItemsShareOneCreatedLogMessageInstance()
    {
        await using var ctx = NewContext();
        var publisher = NewBatchPublisher(ctx);

        var id = await publisher.StartNew([new UnitRequest(), new UnitRequest()], queue: "critical");

        var itemLogs = Staged<JobLog>(ctx).Where(x => x.JobId != id).ToList();
        itemLogs.Count.ShouldBe(2);
        ReferenceEquals(itemLogs[0].Message, itemLogs[1].Message).ShouldBeTrue();
    }

    [TimedFact]
    public async Task Enqueue_TwoJobsInOneQueue_ShareOneCreatedLogMessageInstance()
    {
        await using var ctx = NewContext();
        var publisher = NewPublisher(ctx);

        await publisher.Enqueue(new UnitRequest(), "critical");
        await publisher.Enqueue(new UnitRequest(), "critical");

        var logs = Staged<JobLog>(ctx);
        logs.Count.ShouldBe(2);
        logs[0].Message.ShouldBe("Job created in queue \"critical\"");
        ReferenceEquals(logs[0].Message, logs[1].Message).ShouldBeTrue();
    }

    [TimedFact]
    public async Task Enqueue_QueuesInTurn_EachCreatedLogNamesItsOwnJobsQueue()
    {
        await using var ctx = NewContext();
        var publisher = NewPublisher(ctx);

        var first = await publisher.Enqueue(new UnitRequest(), "alpha");
        var second = await publisher.Enqueue(new UnitRequest(), "beta");
        var third = await publisher.Enqueue(new UnitRequest(), "alpha");

        var logs = Staged<JobLog>(ctx).ToDictionary(x => x.JobId, x => x.Message);
        logs[first].ShouldBe("Job created in queue \"alpha\"");
        logs[second].ShouldBe("Job created in queue \"beta\"");
        logs[third].ShouldBe("Job created in queue \"alpha\"");
    }

    [TimedFact]
    public async Task SaveChangesAsync_AfterStartNew_PersistsTheBatchAndItems()
    {
        await using var ctx = NewContext();
        var publisher = NewBatchPublisher(ctx);
        await publisher.StartNew([new UnitRequest(), new UnitRequest()]);

        await publisher.SaveChangesAsync(Ct);

        ctx.ChangeTracker.Clear();
        (await ctx.Set<Job>().CountAsync(Ct)).ShouldBe(3);
    }

    private static string UniqueQueue() => $"contract-{Guid.NewGuid():N}";

    private static List<T> Staged<T>(TestContext ctx)
        where T : class
    {
        return [.. ctx.ChangeTracker.Entries<T>().Where(x => x.State == EntityState.Added).Select(x => x.Entity)];
    }

    private static DbContextOptions<TContext> InMemory<TContext>()
        where TContext : DbContext
    {
        return new DbContextOptionsBuilder<TContext>()
            .UseInMemoryDatabase($"warp-publisher-{Guid.NewGuid():N}")
            .Options;
    }

    // The storage-contract check reads the model only; nothing connects.
    private static DbContextOptions<FinalizingConventionContext> RetypedOptions()
    {
        return new DbContextOptionsBuilder<FinalizingConventionContext>()
            .UseNpgsql("Host=dummy;Database=warp")
            .Uncached()
            .Options;
    }

    private static TestContext NewContext() => new(InMemory<TestContext>());

    private static ServiceProvider EmptyProvider() => new ServiceCollection().BuildServiceProvider();

    private static Publisher<TestContext> NewPublisher(TestContext ctx, WarpConfiguration? configuration = null)
    {
        return new Publisher<TestContext>(ctx, Options.Create(configuration ?? new WarpConfiguration()), TimeProvider.System, EmptyProvider(), TestTasks.NullTransport, TestTasks.NullSignals);
    }

    private static BatchPublisher<TestContext> NewBatchPublisher(TestContext ctx, WarpConfiguration? configuration = null)
    {
        return new BatchPublisher<TestContext>(ctx, Options.Create(configuration ?? new WarpConfiguration()), TimeProvider.System, EmptyProvider(), TestTasks.NullTransport, TestTasks.NullSignals);
    }

    private sealed class BareContext(DbContextOptions<BareContext> options) : DbContext(options);

    // Collects warp.job.enqueued measurements whose "queue" tag is this test's queue, as (value, kind).
    private sealed class EnqueuedMeter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(long Value, string? Kind)> _measurements = [];
        private readonly Lock _lock = new();

        public EnqueuedMeter(string queue)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (string.Equals(instrument.Meter.Name, "Warp", StringComparison.Ordinal)
                    && string.Equals(instrument.Name, "warp.job.enqueued", StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                string? taggedQueue = null;
                string? kind = null;
                foreach (var tag in tags)
                {
                    if (string.Equals(tag.Key, "queue", StringComparison.Ordinal))
                    {
                        taggedQueue = tag.Value as string;
                    }

                    if (string.Equals(tag.Key, "kind", StringComparison.Ordinal))
                    {
                        kind = tag.Value as string;
                    }
                }

                if (string.Equals(taggedQueue, queue, StringComparison.Ordinal))
                {
                    lock (_lock)
                    {
                        _measurements.Add((value, kind));
                    }
                }
            });
            _listener.Start();
        }

        public List<(long Value, string? Kind)> Measurements
        {
            get
            {
                lock (_lock)
                {
                    return [.. _measurements];
                }
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
