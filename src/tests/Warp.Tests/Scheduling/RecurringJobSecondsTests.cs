using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Scheduling;

/// <summary>
/// A 6-part cron (leading seconds field) is accepted at registration, so registration and the
/// scheduler must also parse it as 6 parts (both used the 5-part default and threw).
/// </summary>
[GenerateDatabaseTests]
public abstract class RecurringJobSecondsTestsBase : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 10, TimeSpan.Zero);

    private readonly IDatabaseFixture _fixture;

    protected RecurringJobSecondsTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_SixPartCron_StoresNextExecutionToTheSecond()
    {
        var publisher = new RecurringJobPublisher<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new FakeLockProvider());

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "every-30-seconds", "*/30 * * * * *");

        var recurring = await _fixture.CreateContext().Set<RecurringJob>()
            .Where(x => x.Name == "every-30-seconds")
            .FirstAsync(Ct);
        recurring.NextExecution.ShouldBe(new DateTime(2026, 11, 30, 12, 0, 30, DateTimeKind.Utc));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_SixPartCron_CreatesJobAndAdvancesNextExecutionToTheSecond()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<RecurringJob>().Add(new RecurringJob
        {
            Name = "every-30-seconds",
            Message = "{}",
            Type = typeof(UnitRequest).AssemblyQualifiedName!,
            Cron = "*/30 * * * * *",
            CreatedAt = Now.UtcDateTime.AddMinutes(-1),
            NextExecution = Now.UtcDateTime.AddSeconds(-10),
        });
        await ctx.SaveChangesAsync(Ct);

        var scheduler = TestTasks.CreateRecurringJobScheduler(_fixture.CreateContext(), new FakeTimeProvider(Now));
        await scheduler.ScheduleRecurringJobsAsync(CancellationToken.None);

        var readCtx = _fixture.CreateContext();
        var recurring = await readCtx.Set<RecurringJob>()
            .Where(x => x.Name == "every-30-seconds")
            .FirstAsync(Ct);
        recurring.NextExecution.ShouldBe(new DateTime(2026, 11, 30, 12, 0, 30, DateTimeKind.Utc));
        var jobs = await readCtx.Set<Job>()
            .Where(x => x.Kind == JobKind.Job)
            .CountAsync(Ct);
        jobs.ShouldBe(1);
    }
}
