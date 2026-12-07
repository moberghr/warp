using Shouldly;
using Warp.Core.Bridging;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Bridging;

[GenerateDatabaseTests]
public abstract class BridgeJobDetailTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected BridgeJobDetailTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task GetJobDetailById_ReceivedJobWithLocalSender_LinksTheSenderJob()
    {
        var senderId = Guid.NewGuid();
        var receivedId = Guid.NewGuid();
        var created = new DateTime(2026, 12, 1, 10, 0, 5, DateTimeKind.Utc);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(NewJob(senderId, "OrderPlaced", created.AddSeconds(-10), new()
        {
            [BridgeMetadataKeys.TargetKind] = "sqs",
            [BridgeMetadataKeys.TargetAddress] = "https://queue.example/000000000000/orders",
            [BridgeMetadataKeys.TargetMessageId] = "m-1",
        }));
        ctx.Set<Job>().Add(NewJob(receivedId, "OrderPlaced", created, new()
        {
            [BridgeMetadataKeys.SourceKind] = "sqs",
            [BridgeMetadataKeys.SourceAddress] = "https://queue.example/000000000000/orders",
            [BridgeMetadataKeys.SourceMessageId] = "m-1",
            [BridgeMetadataKeys.SourceSentAt] = "2026-12-01T10:00:01.5000000Z",
            [BridgeMetadataKeys.SourceSenderJobId] = senderId.ToString(),
        }));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var detail = await new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetJobDetailById(receivedId);

        detail.ShouldNotBeNull();
        detail.BridgeTarget.ShouldBeNull();
        var source = detail.BridgeSource.ShouldNotBeNull();
        source.Kind.ShouldBe("sqs");
        source.WaitMs.ShouldBe(3500);
        source.SenderJobId.ShouldBe(senderId);
        source.SenderJob.ShouldNotBeNull().Id.ShouldBe(senderId);
    }

    [TimedFact]
    public async Task GetJobDetailById_SenderInAnotherDatabase_KeepsTheIdWithoutALink()
    {
        var receivedId = Guid.NewGuid();
        var foreignSender = Guid.NewGuid();
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(NewJob(receivedId, "OrderPlaced", DateTime.UtcNow, new()
        {
            [BridgeMetadataKeys.SourceKind] = "sqs",
            [BridgeMetadataKeys.SourceAddress] = "q",
            [BridgeMetadataKeys.SourceSenderJobId] = foreignSender.ToString(),
        }));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var detail = await new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetJobDetailById(receivedId);

        var source = detail.ShouldNotBeNull().BridgeSource.ShouldNotBeNull();
        source.SenderJobId.ShouldBe(foreignSender);
        source.SenderJob.ShouldBeNull();
    }

    [TimedFact]
    public async Task GetJobDetailById_SendJob_ReadsTheTarget()
    {
        var jobId = Guid.NewGuid();
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(NewJob(jobId, "OrderPlaced", DateTime.UtcNow, new()
        {
            [BridgeMetadataKeys.TargetKind] = "sns",
            [BridgeMetadataKeys.TargetAddress] = "arn:example:orders",
        }));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var detail = await new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetJobDetailById(jobId);

        var target = detail.ShouldNotBeNull().BridgeTarget.ShouldNotBeNull();
        target.Kind.ShouldBe("sns");
        target.Address.ShouldBe("arn:example:orders");
        target.MessageId.ShouldBeNull();
        detail.BridgeSource.ShouldBeNull();
    }

    private static Job NewJob(Guid id, string type, DateTime created, Dictionary<string, object> metadata) => new()
    {
        Id = id,
        Kind = JobKind.Job,
        Type = type,
        CurrentState = State.Completed,
        CreateTime = created,
        ScheduleTime = created,
        Queue = "default",
        Metadata = MetadataSerializer.Serialize(metadata),
    };
}
