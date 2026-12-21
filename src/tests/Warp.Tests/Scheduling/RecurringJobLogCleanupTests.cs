using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Notifications;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Worker.Services;

namespace Warp.Tests.Scheduling;

[GenerateDatabaseTests]
public abstract class RecurringJobLogCleanupTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected RecurringJobLogCleanupTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task CleanupRecurringJobLogs_KeepsLast100PerRecurringJob()
    {
        // Arrange: 150 logs for recurring job 1, 50 for recurring job 2
        var ctx = _fixture.CreateContext();

        var rj1 = new RecurringJob { Name = "rj-1", Cron = "* * * * *", CreatedAt = DateTime.UtcNow };
        var rj2 = new RecurringJob { Name = "rj-2", Cron = "* * * * *", CreatedAt = DateTime.UtcNow };
        ctx.Set<RecurringJob>().AddRange(rj1, rj2);
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        for (var i = 0; i < 150; i++)
        {
            ctx.Set<RecurringJobLog>().Add(new RecurringJobLog
            {
                RecurringJobId = rj1.Id,
                CreatedAt = DateTime.UtcNow.AddMinutes(-150 + i),
            });
        }

        for (var i = 0; i < 50; i++)
        {
            ctx.Set<RecurringJobLog>().Add(new RecurringJobLog
            {
                RecurringJobId = rj2.Id,
                CreatedAt = DateTime.UtcNow.AddMinutes(-50 + i),
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var cleanCtx = _fixture.CreateContext();
        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(cleanCtx, TimeProvider.System).CleanupRecurringJobLogsAsync(CancellationToken.None);

        // Assert
        var readCtx = _fixture.CreateContext();
        var rj1Count = await readCtx.Set<RecurringJobLog>().CountAsync(l => l.RecurringJobId == rj1.Id, Xunit.TestContext.Current.CancellationToken);
        var rj2Count = await readCtx.Set<RecurringJobLog>().CountAsync(l => l.RecurringJobId == rj2.Id, Xunit.TestContext.Current.CancellationToken);

        rj1Count.ShouldBe(100, "Should keep only last 100 for rj1");
        rj2Count.ShouldBe(50, "Should keep all 50 for rj2 (under limit)");
    }

    [TimedFact]
    public async Task CleanupRecurringJobLogs_DeletesOldestEntries()
    {
        // Arrange: 110 logs, verify the 10 oldest are deleted
        var ctx = _fixture.CreateContext();
        var rj = new RecurringJob { Name = "oldest-test", Cron = "* * * * *", CreatedAt = DateTime.UtcNow };
        ctx.Set<RecurringJob>().Add(rj);
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        for (var i = 0; i < 110; i++)
        {
            ctx.Set<RecurringJobLog>().Add(new RecurringJobLog
            {
                RecurringJobId = rj.Id,
                CreatedAt = DateTime.UtcNow.AddMinutes(-110 + i),
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Get the newest entry's CreatedAt before cleanup
        var newestBefore = await _fixture.CreateContext().Set<RecurringJobLog>()
            .Where(l => l.RecurringJobId == rj.Id)
            .MaxAsync(l => l.CreatedAt, Xunit.TestContext.Current.CancellationToken);

        // Act
        var cleanCtx = _fixture.CreateContext();
        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(cleanCtx, TimeProvider.System).CleanupRecurringJobLogsAsync(CancellationToken.None);

        // Assert: oldest entry should now be the 11th from the original set
        var readCtx = _fixture.CreateContext();
        var oldest = await readCtx.Set<RecurringJobLog>()
            .Where(l => l.RecurringJobId == rj.Id)
            .MinAsync(l => l.CreatedAt, Xunit.TestContext.Current.CancellationToken);

        var count = await readCtx.Set<RecurringJobLog>()
            .Where(l => l.RecurringJobId == rj.Id)
            .CountAsync(Xunit.TestContext.Current.CancellationToken);

        count.ShouldBe(100);
        oldest.ShouldBeGreaterThan(newestBefore.AddMinutes(-100), "Oldest surviving entry should be within the last 100");
    }

    [TimedFact]
    public async Task CleanupRecurringJobLogs_ExactlyAtLimit_DoesNotDelete()
    {
        // Arrange: exactly 100 logs — should NOT trigger cleanup (> 100, not >= 100)
        var ctx = _fixture.CreateContext();
        var rj = new RecurringJob { Name = "exact-100", Cron = "* * * * *", CreatedAt = DateTime.UtcNow };
        ctx.Set<RecurringJob>().Add(rj);
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        for (var i = 0; i < 100; i++)
        {
            ctx.Set<RecurringJobLog>().Add(new RecurringJobLog
            {
                RecurringJobId = rj.Id,
                CreatedAt = DateTime.UtcNow.AddMinutes(-100 + i),
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var cleanCtx = _fixture.CreateContext();
        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(cleanCtx, TimeProvider.System).CleanupRecurringJobLogsAsync(CancellationToken.None);

        // Assert — all 100 should remain
        var readCtx = _fixture.CreateContext();
        var count = await readCtx.Set<RecurringJobLog>().CountAsync(x => x.RecurringJobId == rj.Id, Xunit.TestContext.Current.CancellationToken);
        count.ShouldBe(100);
    }

    [TimedFact]
    public async Task CleanupRecurringJobLogs_NoLogsDoesNothing()
    {
        var cleanCtx = _fixture.CreateContext();
        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(cleanCtx, TimeProvider.System).CleanupRecurringJobLogsAsync(CancellationToken.None);

        var readCtx = _fixture.CreateContext();
        var count = await readCtx.Set<RecurringJobLog>().CountAsync(Xunit.TestContext.Current.CancellationToken);
        count.ShouldBe(0);
    }

    [TimedFact]
    public async Task CleanupRecurringJobLogs_RealRunBehindMoreThan100Skips_KeepsTheRunWithinTheLimit()
    {
        var recurringJobId = await SeedHistoryAsync("disabled-after-run", [false, false, .. Enumerable.Repeat(true, 150)]);
        var before = await ReadLogsAsync(recurringJobId);

        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .CleanupRecurringJobLogsAsync(Xunit.TestContext.Current.CancellationToken);

        // The newest real run (not the older one) plus the newest 99 skips.
        var after = await ReadLogsAsync(recurringJobId);
        after.Select(x => x.Id).ShouldBe([before[1].Id, .. before.TakeLast(99).Select(x => x.Id)]);

        // What the dashboard reads is that run.
        var service = new RecurringJobService<TestContext>(_fixture.CreateContext(), TimeProvider.System, new NullNotificationTransport(), Warp.Tests.Helpers.TestTasks.NullSignals);
        var model = await service.GetRecurringJob("disabled-after-run");

        model.ShouldNotBeNull();
        model.HasLastRun.ShouldBeTrue();
        model.LastRunAt.ShouldBe(before[1].CreatedAt);
        model.LastState.ShouldBe(State.Completed);
    }

    [TimedFact]
    public async Task CleanupRecurringJobLogs_RealRunAmongTheNewest100_KeepsExactlyTheNewest100()
    {
        var recurringJobId = await SeedHistoryAsync("recent-run", [.. Enumerable.Repeat(true, 120), false, .. Enumerable.Repeat(true, 10)]);
        var before = await ReadLogsAsync(recurringJobId);

        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .CleanupRecurringJobLogsAsync(Xunit.TestContext.Current.CancellationToken);

        var after = await ReadLogsAsync(recurringJobId);
        after.Select(x => x.Id).ShouldBe(before.TakeLast(100).Select(x => x.Id));
    }

    [TimedFact]
    public async Task CleanupRecurringJobLogs_OnlySkips_KeepsTheNewest100()
    {
        var recurringJobId = await SeedHistoryAsync("never-ran", Enumerable.Repeat(true, 150));
        var before = await ReadLogsAsync(recurringJobId);

        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .CleanupRecurringJobLogsAsync(Xunit.TestContext.Current.CancellationToken);

        var after = await ReadLogsAsync(recurringJobId);
        after.Select(x => x.Id).ShouldBe(before.TakeLast(100).Select(x => x.Id));
    }

    [TimedFact]
    public async Task CleanupRecurringJobLogs_RunStillAliveBehindTheNewest100_KeepsItsRow()
    {
        // History from before the one-run check: an old run still processing behind 120 newer rows. Its
        // row is what tells the scheduler and a trigger that a run is alive.
        var ctx = _fixture.CreateContext();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var recurringJob = new RecurringJob { Name = "long-run", Cron = "* * * * *", CreatedAt = start };
        ctx.Set<RecurringJob>().Add(recurringJob);
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        var alive = new Warp.Core.Entities.Job { Id = Guid.NewGuid(), Kind = JobKind.Job, CurrentState = State.Processing, Type = "t", Message = "{}", CreateTime = start, ScheduleTime = start, Queue = "default" };
        ctx.Set<Warp.Core.Entities.Job>().Add(alive);
        ctx.Set<RecurringJobLog>().Add(new RecurringJobLog { RecurringJobId = recurringJob.Id, JobId = alive.Id, CreatedAt = start });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        ctx.Set<RecurringJobLog>().AddRange(Enumerable.Range(1, 120).Select(x =>
            new RecurringJobLog
            {
                RecurringJobId = recurringJob.Id,
                FinalState = State.Completed,
                CreatedAt = start.AddMinutes(x),
            }));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        var before = await ReadLogsAsync(recurringJob.Id);

        await Warp.Tests.Helpers.TestTasks.CreateExpirationCleanup(_fixture.CreateContext(), TimeProvider.System)
            .CleanupRecurringJobLogsAsync(Xunit.TestContext.Current.CancellationToken);

        // The live run's row, beside the newest 100.
        var after = await ReadLogsAsync(recurringJob.Id);
        after.Select(x => x.Id).ShouldBe([before[0].Id, .. before.TakeLast(100).Select(x => x.Id)]);
    }

    // One row per entry, oldest first; true = skipped.
    private async Task<int> SeedHistoryAsync(string name, IEnumerable<bool> skips)
    {
        var ctx = _fixture.CreateContext();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var recurringJob = new RecurringJob { Name = name, Cron = "* * * * *", CreatedAt = start };
        ctx.Set<RecurringJob>().Add(recurringJob);
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        ctx.Set<RecurringJobLog>().AddRange(skips.Select((x, i) =>
            new RecurringJobLog
            {
                RecurringJobId = recurringJob.Id,
                Skipped = x,
                FinalState = x ? null : State.Completed,
                CreatedAt = start.AddMinutes(i),
            }));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        return recurringJob.Id;
    }

    private async Task<List<RecurringJobLog>> ReadLogsAsync(int recurringJobId)
        => await _fixture.CreateContext().Set<RecurringJobLog>()
            .AsNoTracking()
            .Where(x => x.RecurringJobId == recurringJobId)
            .OrderBy(x => x.Id)
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
}
