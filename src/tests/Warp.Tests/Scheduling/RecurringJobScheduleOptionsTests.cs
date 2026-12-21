using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Notifications;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Scheduling;

/// <summary>
/// A recurring job's time zone (daylight-saving gaps and repeats included), its missed-run policy
/// and its end (an instant or a run count), through registration and the scheduler (#556).
/// </summary>
[GenerateDatabaseTests]
public abstract class RecurringJobScheduleOptionsTestsBase : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 10, TimeSpan.Zero);

    private readonly IDatabaseFixture _fixture;

    protected RecurringJobScheduleOptionsTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private static TimeZoneInfo Zagreb => TimeZoneInfo.FindSystemTimeZoneById("Europe/Zagreb");

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_TimeZone_ReadsTheCronInThatZone()
    {
        var publisher = new RecurringJobPublisher<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new FakeLockProvider());

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "morning", "0 9 * * *", new RecurringJobOptions { TimeZone = Zagreb });

        // 09:00 in Zagreb in winter is 08:00 UTC.
        var stored = await ReadAsync("morning");
        stored.TimeZoneId.ShouldBe(Zagreb.Id);
        stored.NextExecution.ShouldBe(Utc(2026, 12, 1, 8, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_NextTimeInTheHourSkippedByDaylightSaving_RunsAtTheEndOfTheGap()
    {
        // 28 March 2027 the clocks in Zagreb go from 02:00 to 03:00, so 02:30 does not exist that day.
        var due = Utc(2027, 3, 27, 1, 30);
        await SeedAsync("night", "30 2 * * *", due, x => x.TimeZoneId = Zagreb.Id);

        await ScheduleAsync(new DateTimeOffset(due.AddSeconds(10)));

        // 03:00 summer time is 01:00 UTC.
        var stored = await ReadAsync("night");
        stored.NextExecution.ShouldBe(Utc(2027, 3, 28, 1, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_TimeInTheHourRepeatedByDaylightSaving_RunsItOnce()
    {
        // 31 October 2027 the clocks in Zagreb go from 03:00 back to 02:00, so 02:30 happens twice:
        // 00:30 UTC in summer time and 01:30 UTC in winter time. It fires at the first only.
        var due = Utc(2027, 10, 31, 0, 30);
        await SeedAsync("night", "30 2 * * *", due, x => x.TimeZoneId = Zagreb.Id);

        await ScheduleAsync(new DateTimeOffset(due.AddSeconds(10)));

        var stored = await ReadAsync("night");
        stored.NextExecution.ShouldBe(Utc(2027, 11, 1, 1, 30));
        (await CountJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_StepCronInTheHourRepeatedByDaylightSaving_RunsInBothCopies()
    {
        // */30 runs by the clock: after 02:30 summer time (00:30 UTC) comes 02:00 winter time (01:00 UTC).
        var due = Utc(2027, 10, 31, 0, 30);
        await SeedAsync("half-hourly", "*/30 * * * *", due, x => x.TimeZoneId = Zagreb.Id);

        await ScheduleAsync(new DateTimeOffset(due.AddSeconds(10)));

        var stored = await ReadAsync("half-hourly");
        stored.NextExecution.ShouldBe(Utc(2027, 10, 31, 1, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_RunOnceAfterDowntime_FiresOneJobForEveryMissedOccurrence()
    {
        // Due at 09:00, the scheduler is back at 12:00:10: 09, 10, 11 and 12 o'clock are due.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 9, 0), x => x.MissedRuns = MissedRunPolicy.RunOnce);

        await ScheduleAsync(Now);

        var stored = await ReadAsync("hourly");
        (await CountJobsAsync()).ShouldBe(1);
        stored.RunCount.ShouldBe(1);
        stored.LastExecution.ShouldBe(Utc(2026, 11, 30, 9, 0));
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_RunAllAfterDowntime_FiresOneJobPerMissedOccurrence()
    {
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 9, 0), x => x.MissedRuns = MissedRunPolicy.RunAll);

        await ScheduleAsync(Now);

        var stored = await ReadAsync("hourly");
        (await CountJobsAsync()).ShouldBe(4);
        stored.RunCount.ShouldBe(4);
        stored.LastExecution.ShouldBe(Utc(2026, 11, 30, 12, 0));
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_RunAllWithMoreMissedThanOneTickTakes_LeavesTheRestDue()
    {
        // Every minute from 09:00 to 12:00 is 181 occurrences; one tick fires 100.
        var due = Utc(2026, 11, 30, 9, 0);
        await SeedAsync("minutely", "* * * * *", due, x => x.MissedRuns = MissedRunPolicy.RunAll);

        await ScheduleAsync(Now);

        var stored = await ReadAsync("minutely");
        (await CountJobsAsync()).ShouldBe(100);
        stored.NextExecution.ShouldBe(due.AddMinutes(100));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_NoPolicyAfterDowntime_DoesNotCatchUp()
    {
        // A definition registered without a policy (or before the column existed) skips: back at 12:05,
        // nothing runs until 13:00.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 9, 0), _ => { });

        await ScheduleAsync(new DateTimeOffset(Utc(2026, 11, 30, 12, 5)));

        var stored = await ReadAsync("hourly");
        (await CountJobsAsync()).ShouldBe(0);
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_SkipFoundTwoSchedulerIntervalsLate_StillRuns()
    {
        // The on-time window is twice RecurringJobSchedulerInterval (15 s by default): a pass on the normal
        // cadence, even one delayed by a lease moving to another server, finds the occurrence inside it.
        var due = Utc(2026, 12, 1, 10, 0);
        await SeedAsync("daily", "0 10 * * *", due, _ => { });

        await ScheduleAsync(new DateTimeOffset(due.AddSeconds(30)));

        (await CountJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_SkipFoundLaterThanTwoSchedulerIntervals_DoesNotRunThatDay()
    {
        // No scheduler ran at 10:00 (a restart across it): the daily run is dropped and the next is tomorrow.
        var due = Utc(2026, 12, 1, 10, 0);
        await SeedAsync("daily", "0 10 * * *", due, _ => { });

        await ScheduleAsync(new DateTimeOffset(due.AddSeconds(31)));

        var stored = await ReadAsync("daily");
        (await CountJobsAsync()).ShouldBe(0);
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(1);
        stored.NextExecution.ShouldBe(Utc(2026, 12, 2, 10, 0));
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_WithoutOptions_StoresSkip()
    {
        var publisher = new RecurringJobPublisher<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new FakeLockProvider());

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "plain", "0 * * * *");

        (await ReadAsync("plain")).MissedRuns.ShouldBe(MissedRunPolicy.Skip);
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_SkipWithEveryMissedOccurrenceLate_FiresNothingAndLogsOneSkip()
    {
        // At 12:30:10 the newest due occurrence (12:00) is half an hour late too.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 9, 0), x => x.MissedRuns = MissedRunPolicy.Skip);

        await ScheduleAsync(Now.AddMinutes(30));

        var stored = await ReadAsync("hourly");
        (await CountJobsAsync()).ShouldBe(0);
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(1);
        stored.RunCount.ShouldBe(0);
        stored.LastExecution.ShouldBeNull();
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
    }

    [TimedFact]
    public async Task ExecuteAsync_SkipDroppedMissedRuns_ReportsThemApartFromScheduledAndDisabled()
    {
        // One definition runs, one Skip definition drops everything it missed: the server-task history
        // must not count the drop as a scheduled job or as a disabled skip.
        await SeedAsync("runs", "*/30 * * * *", Utc(2026, 11, 30, 12, 30), _ => { });
        await SeedAsync("drops", "0 * * * *", Utc(2026, 11, 30, 9, 0), _ => { });
        var scheduler = TestTasks.CreateRecurringJobScheduler(_fixture.CreateContext(), new FakeTimeProvider(Now.AddMinutes(30)));

        var message = await scheduler.ExecuteAsync(CancellationToken.None);

        message.ShouldBe("Scheduled 1 recurring jobs, skipped 0 disabled, skipped missed runs of 1");
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_SkipWithTheNewestOccurrenceOnTime_FiresOnlyThatOne()
    {
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 9, 0), x => x.MissedRuns = MissedRunPolicy.Skip);

        await ScheduleAsync(Now);

        var stored = await ReadAsync("hourly");
        (await CountJobsAsync()).ShouldBe(1);
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(1);
        stored.LastExecution.ShouldBe(Utc(2026, 11, 30, 12, 0));
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_SkipWithNothingMissed_FiresWithoutASkip()
    {
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 12, 0), x => x.MissedRuns = MissedRunPolicy.Skip);

        await ScheduleAsync(Now);

        var stored = await ReadAsync("hourly");
        (await CountJobsAsync()).ShouldBe(1);
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(0);
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_LastOfMaxRuns_FiresAndEndsTheDefinition()
    {
        await SeedAsync("twice", "0 * * * *", Utc(2026, 11, 30, 12, 0), x =>
        {
            x.MaxRuns = 2;
            x.RunCount = 1;
        });

        await ScheduleAsync(Now);

        var stored = await ReadAsync("twice");
        (await CountJobsAsync()).ShouldBe(1);
        stored.RunCount.ShouldBe(2);
        stored.NextExecution.ShouldBeNull();
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_RunAllPastMaxRuns_FiresOnlyTheRunsLeft()
    {
        await SeedAsync("thrice", "0 * * * *", Utc(2026, 11, 30, 9, 0), x =>
        {
            x.MissedRuns = MissedRunPolicy.RunAll;
            x.MaxRuns = 3;
        });

        await ScheduleAsync(Now);

        var stored = await ReadAsync("thrice");
        (await CountJobsAsync()).ShouldBe(3);
        stored.RunCount.ShouldBe(3);
        stored.NextExecution.ShouldBeNull();
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_NextOccurrencePastEndAt_FiresAndEndsTheDefinition()
    {
        await SeedAsync("until", "0 * * * *", Utc(2026, 11, 30, 12, 0), x => x.EndAt = Utc(2026, 11, 30, 12, 30));

        await ScheduleAsync(Now);

        var stored = await ReadAsync("until");
        (await CountJobsAsync()).ShouldBe(1);
        stored.NextExecution.ShouldBeNull();
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_RunAllWithEndAtInsideTheDowntime_FiresOnlyTheOccurrencesBeforeIt()
    {
        await SeedAsync("until", "0 * * * *", Utc(2026, 11, 30, 9, 0), x =>
        {
            x.MissedRuns = MissedRunPolicy.RunAll;
            x.EndAt = Utc(2026, 11, 30, 10, 30);
        });

        await ScheduleAsync(Now);

        var stored = await ReadAsync("until");
        (await CountJobsAsync()).ShouldBe(2);
        stored.LastExecution.ShouldBe(Utc(2026, 11, 30, 10, 0));
        stored.NextExecution.ShouldBeNull();
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_EndAtAlreadyPassed_RegistersAnEndedDefinition()
    {
        var publisher = new RecurringJobPublisher<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new FakeLockProvider());

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "over", "0 * * * *", new RecurringJobOptions { EndAt = Now.AddDays(-1) });

        (await ReadAsync("over")).NextExecution.ShouldBeNull();
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_SameScheduleWhileAnOccurrenceIsMissed_KeepsItDue()
    {
        // An app that registers on every start must not move an occurrence missed during its downtime.
        var missed = Utc(2026, 11, 30, 9, 0);
        await SeedAsync("hourly", "0 * * * *", missed, _ => { });
        var publisher = new RecurringJobPublisher<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new FakeLockProvider());

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "hourly", "0 * * * *", new RecurringJobOptions { MissedRuns = MissedRunPolicy.RunAll });

        var stored = await ReadAsync("hourly");
        stored.NextExecution.ShouldBe(missed);
        stored.MissedRuns.ShouldBe(MissedRunPolicy.RunAll);
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_DefinitionThatReachedMaxRuns_StaysEnded()
    {
        await SeedAsync("once", "0 * * * *", null, x =>
        {
            x.MaxRuns = 1;
            x.RunCount = 1;
        });
        var publisher = new RecurringJobPublisher<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new FakeLockProvider());

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "once", "0 * * * *", new RecurringJobOptions { MaxRuns = 1 });

        var stored = await ReadAsync("once");
        stored.NextExecution.ShouldBeNull();
        stored.RunCount.ShouldBe(1);
    }

    [TimedFact]
    public async Task TriggerRecurringJob_EndedDefinition_RunsWithoutCountingTowardMaxRuns()
    {
        await SeedAsync("once", "0 * * * *", null, x =>
        {
            x.MaxRuns = 1;
            x.RunCount = 1;
        });
        var svc = new RecurringJobService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals);

        await svc.TriggerRecurringJob("once");

        var stored = await ReadAsync("once");
        (await CountJobsAsync()).ShouldBe(1);
        stored.RunCount.ShouldBe(1);
        stored.NextExecution.ShouldBeNull();
    }

    [TimedFact]
    public async Task GetRecurringJob_WithOptions_ReportsThem()
    {
        await SeedAsync("morning", "0 9 * * *", Utc(2026, 12, 1, 8, 0), x =>
        {
            x.TimeZoneId = Zagreb.Id;
            x.MissedRuns = MissedRunPolicy.Skip;
            x.EndAt = Utc(2027, 1, 1, 0, 0);
            x.MaxRuns = 10;
            x.RunCount = 4;
        });
        var svc = new RecurringJobService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals);

        var detail = await svc.GetRecurringJob("morning");

        detail.ShouldNotBeNull();
        detail.TimeZone.ShouldBe(Zagreb.Id);
        detail.MissedRuns.ShouldBe(MissedRunPolicy.Skip);
        detail.EndAt.ShouldBe(Utc(2027, 1, 1, 0, 0));
        detail.MaxRuns.ShouldBe(10);
        detail.RunCount.ShouldBe(4);
    }

    private static DateTime Utc(int year, int month, int day, int hour, int minute) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    private async Task SeedAsync(string name, string cron, DateTime? nextExecution, Action<RecurringJob> configure)
    {
        var ctx = _fixture.CreateContext();
        var recurring = new RecurringJob
        {
            Name = name,
            Message = "{}",
            Type = typeof(UnitRequest).AssemblyQualifiedName!,
            Cron = cron,
            CreatedAt = Now.UtcDateTime.AddDays(-1),
            NextExecution = nextExecution,
        };
        configure(recurring);
        ctx.Set<RecurringJob>().Add(recurring);
        await ctx.SaveChangesAsync(Ct);
    }

    private async Task ScheduleAsync(DateTimeOffset now)
    {
        var scheduler = TestTasks.CreateRecurringJobScheduler(_fixture.CreateContext(), new FakeTimeProvider(now));
        await scheduler.ScheduleRecurringJobsAsync(CancellationToken.None);
    }

    private async Task<RecurringJob> ReadAsync(string name) =>
        await _fixture.CreateContext().Set<RecurringJob>()
            .AsNoTracking()
            .Where(x => x.Name == name)
            .FirstAsync(Ct);

    private async Task<int> CountJobsAsync() =>
        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Kind == JobKind.Job)
            .CountAsync(Ct);

    private async Task<int> CountLogsAsync(int recurringJobId, bool skipped) =>
        await _fixture.CreateContext().Set<RecurringJobLog>()
            .Where(x => x.RecurringJobId == recurringJobId)
            .Where(x => x.Skipped == skipped)
            .CountAsync(Ct);
}
