using Cronos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Handlers;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Scheduling;

/// <summary>
/// NoDb coverage for <see cref="RecurringJobPublisher{TContext}"/>: the cron validation (5 or 6 parts,
/// reported as an <see cref="ArgumentException"/> before the lock is taken), the lock name the definition
/// is registered under, and the update of an existing definition. Runs on the EF Core in-memory provider.
/// </summary>
[Trait("Category", "NoDb")]
public sealed class RecurringJobPublisherTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [TimedTheory]
    [InlineData("not a cron")]
    [InlineData("99 * * * *")]
    [InlineData("@daily")]
    public async Task AddOrUpdateRecurringJob_InvalidCron_ThrowsArgumentExceptionWrappingTheCronError(string cron)
    {
        await using var ctx = NewContext();
        var publisher = new RecurringJobPublisher<TestContext>(ctx, new FakeTimeProvider(Now), new FakeLockProvider());

        var ex = await Should.ThrowAsync<ArgumentException>(() => publisher.AddOrUpdateRecurringJob(new UnitRequest(), "nightly", cron));

        ex.ParamName.ShouldBe("cronExpression");
        ex.InnerException.ShouldBeOfType<CronFormatException>();
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_NullCron_ThrowsArgumentExceptionWrappingTheNullCheck()
    {
        await using var ctx = NewContext();
        var publisher = new RecurringJobPublisher<TestContext>(ctx, new FakeTimeProvider(Now), new FakeLockProvider());

        var ex = await Should.ThrowAsync<ArgumentException>(() => publisher.AddOrUpdateRecurringJob(new UnitRequest(), "nightly", null!));

        ex.InnerException.ShouldBeOfType<ArgumentNullException>();
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_DefinitionLockHeldElsewhere_TimesOut()
    {
        // The definition is registered under warp:recurring:{name}.
        await using var ctx = NewContext();
        var locks = new FakeLockProvider();
        await using var held = locks.HoldLock("warp:recurring:nightly");
        var publisher = new RecurringJobPublisher<TestContext>(ctx, new FakeTimeProvider(Now), locks);

        await Should.ThrowAsync<TimeoutException>(() => publisher.AddOrUpdateRecurringJob(new UnitRequest(), " nightly ", "0 3 * * *"));
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_ExistingDefinition_UpdatesCronAndNextExecution()
    {
        await using var ctx = NewContext();
        var time = new FakeTimeProvider(Now);
        var publisher = new RecurringJobPublisher<TestContext>(ctx, time, new FakeLockProvider());
        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "nightly", "0 3 * * *");
        time.Advance(TimeSpan.FromMinutes(1));

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "nightly", "0 4 * * *");

        var stored = await ctx.Set<RecurringJob>().SingleAsync(Xunit.TestContext.Current.CancellationToken);
        stored.Cron.ShouldBe("0 4 * * *");
        stored.UpdatedAt.ShouldBe(Now.UtcDateTime.AddMinutes(1));
        stored.NextExecution.ShouldBe(new DateTime(2026, 12, 1, 4, 0, 0, DateTimeKind.Utc));
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_TimeZoneNotOnTheSystem_ThrowsArgumentException()
    {
        // The scheduler finds the zone again by its id, so a custom zone it could never find is refused.
        await using var ctx = NewContext();
        var publisher = new RecurringJobPublisher<TestContext>(ctx, new FakeTimeProvider(Now), new FakeLockProvider());
        var custom = TimeZoneInfo.CreateCustomTimeZone("Warp/Nowhere", TimeSpan.FromHours(3), "Nowhere", "Nowhere");

        var ex = await Should.ThrowAsync<ArgumentException>(() => publisher.AddOrUpdateRecurringJob(new UnitRequest(), "nightly", "0 3 * * *", new RecurringJobOptions { TimeZone = custom }));

        ex.InnerException.ShouldBeOfType<TimeZoneNotFoundException>();
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_CustomZoneReusingASystemIdWithOtherRules_ThrowsArgumentExceptionNamingTheId()
    {
        // Only the id is stored, so the scheduler would read UTC's rules, not this zone's +03:00.
        await using var ctx = NewContext();
        var publisher = new RecurringJobPublisher<TestContext>(ctx, new FakeTimeProvider(Now), new FakeLockProvider());
        var custom = TimeZoneInfo.CreateCustomTimeZone("UTC", TimeSpan.FromHours(3), "UTC", "UTC");

        var ex = await Should.ThrowAsync<ArgumentException>(() => publisher.AddOrUpdateRecurringJob(new UnitRequest(), "nightly", "0 3 * * *", new RecurringJobOptions { TimeZone = custom }));

        ex.Message.ShouldContain("'UTC'");
        (await ctx.Set<RecurringJob>().CountAsync(Xunit.TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    [TimedTheory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task AddOrUpdateRecurringJob_MaxRunsBelowOne_ThrowsArgumentOutOfRange(int maxRuns)
    {
        await using var ctx = NewContext();
        var publisher = new RecurringJobPublisher<TestContext>(ctx, new FakeTimeProvider(Now), new FakeLockProvider());

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => publisher.AddOrUpdateRecurringJob(new UnitRequest(), "nightly", "0 3 * * *", new RecurringJobOptions { MaxRuns = maxRuns }));
    }

    private static TestContext NewContext()
    {
        return new TestContext(
            new DbContextOptionsBuilder<TestContext>()
                .UseInMemoryDatabase($"warp-recurring-{Guid.NewGuid():N}")
                .Options);
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_ImplementationWithoutTheOptionsOverload_ForwardsNullOptions()
    {
        // An implementation written before the options overload existed still compiles and still answers it.
        var older = new ThreeArgumentPublisher();
        IRecurringJobPublisher publisher = older;

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "older", "0 * * * *", options: null);

        older.Calls.ShouldBe(1);
        await Should.ThrowAsync<NotSupportedException>(() => publisher.AddOrUpdateRecurringJob(new UnitRequest(), "older", "0 * * * *", new RecurringJobOptions { MaxRuns = 1 }));
    }

    private sealed class ThreeArgumentPublisher : IRecurringJobPublisher
    {
        public int Calls { get; private set; }

        public Task AddOrUpdateRecurringJob<T>(T message, string name, string cron)
            where T : class, IJob
        {
            Calls++;

            return Task.CompletedTask;
        }
    }
}
