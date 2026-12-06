using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.Inbox;

// Core's inbox table: present in every schema (no bridge registered here), a duplicate id is refused by the
// database, and ExpirationCleanup removes rows past ReceivedMessageRetention.
[GenerateDatabaseTests]
public abstract class ReceivedMessageTestsBase : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;

    protected ReceivedMessageTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task SaveChanges_SameIdTwice_IsRefusedByTheDatabase()
    {
        var id = Guid.NewGuid();
        await SeedAsync(id, Now);
        await using var ctx = _fixture.CreateContext();
        ctx.Set<ReceivedMessage>().Add(new ReceivedMessage { Id = id, Source = "https://sqs/q", ReceivedAt = Now });

        await Should.ThrowAsync<DbUpdateException>(() => ctx.SaveChangesAsync(Ct));

        var stored = await _fixture.CreateContext().Set<ReceivedMessage>().AsNoTracking().SingleAsync(Ct);
        stored.Source.ShouldBe("https://sqs/q");
        stored.ReceivedAt.ShouldBe(Now);
    }

    // The default matches SQS's default message retention (4 days), so a redelivery the queue can still make is
    // recognised as a duplicate without configuring anything.
    [TimedFact]
    public async Task CleanupExpiredReceivedMessages_DefaultRetention_KeepsFourDays()
    {
        var old = Guid.NewGuid();
        var recent = Guid.NewGuid();
        await SeedAsync(old, Now.AddDays(-4).AddMinutes(-1));
        await SeedAsync(recent, Now.AddDays(-4).AddMinutes(1));
        var configuration = new WarpServerConfiguration { ExpirationBatchSize = 1000 };

        var deleted = await CreateCleanup(configuration).CleanupExpiredReceivedMessagesAsync(Ct);

        configuration.ReceivedMessageRetention.ShouldBe(TimeSpan.FromDays(4));
        deleted.ShouldBe(1);
        var remaining = await _fixture.CreateContext().Set<ReceivedMessage>().Select(x => x.Id).ToListAsync(Ct);
        remaining.ShouldBe([recent]);
    }

    [TimedFact]
    public async Task CleanupExpiredReceivedMessages_PastRetention_DeletesOnlyTheOldRows()
    {
        var old = Guid.NewGuid();
        var recent = Guid.NewGuid();
        await SeedAsync(old, Now.AddDays(-1).AddMinutes(-1));
        await SeedAsync(recent, Now.AddHours(-23));

        var deleted = await CreateCleanup(TimeSpan.FromDays(1), batchSize: 1000).CleanupExpiredReceivedMessagesAsync(Ct);

        deleted.ShouldBe(1);
        var remaining = await _fixture.CreateContext().Set<ReceivedMessage>().Select(x => x.Id).ToListAsync(Ct);
        remaining.ShouldBe([recent]);
    }

    [TimedFact]
    public async Task CleanupExpiredReceivedMessages_MoreRowsThanABatch_DeletesThemInBatches()
    {
        await SeedAsync(Guid.NewGuid(), Now.AddDays(-3));
        await SeedAsync(Guid.NewGuid(), Now.AddDays(-3));
        await SeedAsync(Guid.NewGuid(), Now.AddDays(-2));

        var deleted = await CreateCleanup(TimeSpan.FromDays(1), batchSize: 2).CleanupExpiredReceivedMessagesAsync(Ct);

        deleted.ShouldBe(3);
        (await _fixture.CreateContext().Set<ReceivedMessage>().CountAsync(Ct)).ShouldBe(0);
    }

    [TimedFact]
    public async Task CleanupExpiredReceivedMessages_LongerRetention_KeepsEverything()
    {
        await SeedAsync(Guid.NewGuid(), Now.AddDays(-3));

        var deleted = await CreateCleanup(TimeSpan.FromDays(7), batchSize: 1000).CleanupExpiredReceivedMessagesAsync(Ct);

        deleted.ShouldBe(0);
        (await _fixture.CreateContext().Set<ReceivedMessage>().CountAsync(Ct)).ShouldBe(1);
    }

    [TimedFact]
    public async Task CleanupExpiredSentMessages_PastRetention_DeletesOnlyTheOldRows()
    {
        var old = Guid.CreateVersion7();
        var recent = Guid.CreateVersion7();
        await using (var ctx = _fixture.CreateContext())
        {
            ctx.Set<SentMessage>().AddRange(
                new SentMessage { Id = old, QueueId = "0123456789abcdef", SentAt = Now.AddDays(-1).AddMinutes(-1), JobId = Guid.NewGuid(), MessageId = "m-1", TypeName = "OrderPlaced", DurationMs = 4 },
                new SentMessage { Id = recent, QueueId = "0123456789abcdef", SentAt = Now.AddHours(-23), JobId = Guid.NewGuid() });
            await ctx.SaveChangesAsync(Ct);
        }

        var deleted = await CreateCleanup(TimeSpan.FromDays(1), batchSize: 1000).CleanupExpiredSentMessagesAsync(Ct);

        deleted.ShouldBe(1);
        (await _fixture.CreateContext().Set<SentMessage>().Select(x => x.Id).ToListAsync(Ct)).ShouldBe([recent]);
    }

    [TimedFact]
    public async Task CleanupExpiredReceivedMessages_RowExactlyAtTheCutoff_IsKept()
    {
        // The retention is the duplicate-suppression window: a row as old as the retention still suppresses.
        var atCutoff = Guid.NewGuid();
        await SeedAsync(atCutoff, Now.AddDays(-1));
        await SeedAsync(Guid.NewGuid(), Now.AddDays(-1).AddMilliseconds(-10));

        var deleted = await CreateCleanup(TimeSpan.FromDays(1), batchSize: 1000).CleanupExpiredReceivedMessagesAsync(Ct);

        deleted.ShouldBe(1);
        (await _fixture.CreateContext().Set<ReceivedMessage>().Select(x => x.Id).ToListAsync(Ct)).ShouldBe([atCutoff]);
    }

    [TimedFact]
    public async Task CleanupExpiredReceivedMessages_MoreThanATicksBatches_StopsAtTheCapAndLeavesTheRestForTheNextTick()
    {
        // Two batches of one row per tick: the cap that bounds the host's lock transaction (§6.2.1).
        await SeedAsync(Guid.NewGuid(), Now.AddDays(-3));
        await SeedAsync(Guid.NewGuid(), Now.AddDays(-3).AddSeconds(1));
        await SeedAsync(Guid.NewGuid(), Now.AddDays(-3).AddSeconds(2));
        var cleanup = CreateCleanup(TimeSpan.FromDays(1), batchSize: 1, maxBatchesPerTick: 2);

        var deleted = await cleanup.CleanupExpiredReceivedMessagesAsync(Ct);

        deleted.ShouldBe(2);
        (await _fixture.CreateContext().Set<ReceivedMessage>().CountAsync(Ct)).ShouldBe(1);
        (await cleanup.CleanupExpiredReceivedMessagesAsync(Ct)).ShouldBe(1, "the next tick drains the rest");
    }

    [TimedFact]
    public async Task CleanupExpiredSentMessages_MoreThanATicksBatches_StopsAtTheCap()
    {
        await using (var ctx = _fixture.CreateContext())
        {
            ctx.Set<SentMessage>().AddRange(Enumerable.Range(0, 3).Select(x => new SentMessage { Id = Guid.CreateVersion7(), QueueId = "0123456789abcdef", SentAt = Now.AddDays(-3).AddSeconds(x), JobId = Guid.NewGuid() }));
            await ctx.SaveChangesAsync(Ct);
        }

        var deleted = await CreateCleanup(TimeSpan.FromDays(1), batchSize: 1, maxBatchesPerTick: 2).CleanupExpiredSentMessagesAsync(Ct);

        deleted.ShouldBe(2);
        (await _fixture.CreateContext().Set<SentMessage>().CountAsync(Ct)).ShouldBe(1);
    }

    [TimedFact]
    public async Task CleanupExpiredSentMessages_RowExactlyAtTheCutoff_IsKept()
    {
        var atCutoff = Guid.CreateVersion7();
        await using (var ctx = _fixture.CreateContext())
        {
            ctx.Set<SentMessage>().AddRange(
                new SentMessage { Id = atCutoff, QueueId = "0123456789abcdef", SentAt = Now.AddDays(-1), JobId = Guid.NewGuid() },
                new SentMessage { Id = Guid.CreateVersion7(), QueueId = "0123456789abcdef", SentAt = Now.AddDays(-1).AddMilliseconds(-10), JobId = Guid.NewGuid() });
            await ctx.SaveChangesAsync(Ct);
        }

        var deleted = await CreateCleanup(TimeSpan.FromDays(1), batchSize: 1000).CleanupExpiredSentMessagesAsync(Ct);

        deleted.ShouldBe(1);
        (await _fixture.CreateContext().Set<SentMessage>().Select(x => x.Id).ToListAsync(Ct)).ShouldBe([atCutoff]);
    }

    [TimedFact]
    public async Task ExecuteAsync_SweepsBothBridgeTables()
    {
        await SeedAsync(Guid.NewGuid(), Now.AddDays(-2));
        await using (var ctx = _fixture.CreateContext())
        {
            ctx.Set<SentMessage>().Add(new SentMessage { Id = Guid.CreateVersion7(), QueueId = "0123456789abcdef", SentAt = Now.AddDays(-2), JobId = Guid.NewGuid() });
            await ctx.SaveChangesAsync(Ct);
        }

        await CreateCleanup(TimeSpan.FromDays(1), batchSize: 1000).ExecuteAsync(Ct);

        (await _fixture.CreateContext().Set<ReceivedMessage>().CountAsync(Ct)).ShouldBe(0);
        (await _fixture.CreateContext().Set<SentMessage>().CountAsync(Ct)).ShouldBe(0);
    }

    private async Task SeedAsync(Guid id, DateTime receivedAt)
    {
        await using var ctx = _fixture.CreateContext();
        ctx.Set<ReceivedMessage>().Add(new ReceivedMessage
        {
            Id = id,
            Source = "https://sqs/q",
            ReceivedAt = receivedAt,
            QueueId = "0123456789abcdef",
            JobId = Guid.NewGuid(),
            MessageId = "m-1",
            TypeName = "OrderPlaced",
            SentAt = receivedAt.AddSeconds(-1),
        });
        await ctx.SaveChangesAsync(Ct);
    }

    // maxBatchesPerTick: the sweep's per-tick cap (100 in production), lowered so a few rows reach it.
    private ExpirationCleanup<TestContext> CreateCleanup(TimeSpan retention, int batchSize, int maxBatchesPerTick = 100)
    {
        var configuration = new WarpServerConfiguration
        {
            ReceivedMessageRetention = retention,
            SentMessageRetention = retention,
            ExpirationBatchSize = batchSize,
        };

        return CreateCleanup(configuration, maxBatchesPerTick);
    }

    private ExpirationCleanup<TestContext> CreateCleanup(WarpServerConfiguration configuration, int maxBatchesPerTick = 100)
    {
        return new ExpirationCleanup<TestContext>(
            new TestServerContext(_fixture.CreateContext()),
            new FakeTimeProvider(new DateTimeOffset(Now)),
            Options.Create(configuration),
            TestNotifiers.EmptyDispatcher())
        {
            MaxSweepBatchesPerTick = maxBatchesPerTick,
        };
    }
}
