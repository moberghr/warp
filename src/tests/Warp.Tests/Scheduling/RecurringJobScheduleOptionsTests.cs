using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.Scheduling;

/// <summary>
/// A recurring job's time zone (daylight-saving gaps and repeats included), what happens to the
/// occurrences it missed, its end (an instant or a run count) and one run alive at a time, through
/// registration and the scheduler (#556).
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
    public async Task ScheduleRecurringJobsAsync_AfterDowntime_DoesNotCatchUp()
    {
        // Due at 09:00, the scheduler is back at 12:05: 09 to 12 o'clock were all missed, nothing runs
        // until 13:00.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 9, 0), _ => { });

        await ScheduleAsync(new DateTimeOffset(Utc(2026, 11, 30, 12, 5)));

        var stored = await ReadAsync("hourly");
        (await CountJobsAsync()).ShouldBe(0);
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_FoundAMinuteLate_StillRuns()
    {
        // The on-time window is twice RecurringJobSchedulerInterval and never under a minute: a pass on
        // the normal cadence, also one delayed by the lease moving to another server, finds it inside.
        var due = Utc(2026, 12, 1, 10, 0);
        await SeedAsync("daily", "0 10 * * *", due, _ => { });

        await ScheduleAsync(new DateTimeOffset(due.AddSeconds(60)));

        (await CountJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_FoundMoreThanAMinuteLate_DoesNotRunThatDay()
    {
        // No scheduler ran at 10:00 (a restart across it): the daily run is dropped and the next is tomorrow.
        var due = Utc(2026, 12, 1, 10, 0);
        await SeedAsync("daily", "0 10 * * *", due, _ => { });

        await ScheduleAsync(new DateTimeOffset(due.AddSeconds(61)));

        var stored = await ReadAsync("daily");
        (await CountJobsAsync()).ShouldBe(0);
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(1);
        stored.NextExecution.ShouldBe(Utc(2026, 12, 2, 10, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_LongerSchedulerInterval_WidensTheWindowToTwoIntervals()
    {
        // Every 90 s: a pass finds an occurrence up to three minutes late.
        var due = Utc(2026, 12, 1, 10, 0);
        await SeedAsync("daily", "0 10 * * *", due, _ => { });
        var configuration = new WarpServerConfiguration { RecurringJobSchedulerInterval = TimeSpan.FromSeconds(90) };
        var scheduler = TestTasks.CreateRecurringJobScheduler(_fixture.CreateContext(), new FakeTimeProvider(new DateTimeOffset(due.AddMinutes(3))), configuration: configuration);

        await scheduler.ScheduleRecurringJobsAsync(CancellationToken.None);

        (await CountJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_EveryMissedOccurrenceLate_FiresNothingAndLogsOneSkip()
    {
        // At 12:30:10 the newest due occurrence (12:00) is half an hour late too.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 9, 0), _ => { });

        await ScheduleAsync(Now.AddMinutes(30));

        var stored = await ReadAsync("hourly");
        (await CountJobsAsync()).ShouldBe(0);
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(1);
        stored.RunCount.ShouldBe(0);
        stored.LastExecution.ShouldBeNull();
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
    }

    [TimedFact]
    public async Task ExecuteAsync_DroppedMissedRuns_ReportsThemApartFromScheduledAndDisabled()
    {
        // One definition runs, one drops everything it missed: the server-task history must not count
        // the drop as a scheduled job or as a disabled skip.
        await SeedAsync("runs", "*/30 * * * *", Utc(2026, 11, 30, 12, 30), _ => { });
        await SeedAsync("drops", "0 * * * *", Utc(2026, 11, 30, 9, 0), _ => { });
        var scheduler = TestTasks.CreateRecurringJobScheduler(_fixture.CreateContext(), new FakeTimeProvider(Now.AddMinutes(30)));

        var message = await scheduler.ExecuteAsync(CancellationToken.None);

        message.ShouldBe("Scheduled 1 recurring jobs, skipped 0 disabled, skipped missed runs of 1");
    }

    [TimedFact]
    public async Task OnCommittedAsync_AfterAPassThatDroppedMissedRuns_WarnsWithTheNameAndTheCount()
    {
        // Due at 09:00, back at 12:00:10: 09, 10 and 11 o'clock are dropped, 12 o'clock runs.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 9, 0), _ => { });
        var logger = new WarningLogger();
        var scheduler = TestTasks.CreateRecurringJobScheduler(_fixture.CreateContext(), new FakeTimeProvider(Now), logger: logger);
        await scheduler.ExecuteAsync(CancellationToken.None);

        await scheduler.OnCommittedAsync(CancellationToken.None);

        logger.Warnings.ShouldHaveSingleItem().ShouldStartWith("Recurring job hourly skipped 3 runs whose time had passed");
    }

    [TimedFact]
    public async Task OnCommittedAsync_AfterAPassThatMissedNothing_DoesNotWarn()
    {
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 12, 0), _ => { });
        var logger = new WarningLogger();
        var scheduler = TestTasks.CreateRecurringJobScheduler(_fixture.CreateContext(), new FakeTimeProvider(Now), logger: logger);
        await scheduler.ExecuteAsync(CancellationToken.None);

        await scheduler.OnCommittedAsync(CancellationToken.None);

        logger.Warnings.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_NewestOccurrenceOnTime_FiresOnlyThatOne()
    {
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 9, 0), _ => { });

        await ScheduleAsync(Now);

        var stored = await ReadAsync("hourly");
        (await CountJobsAsync()).ShouldBe(1);
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(1);
        stored.LastExecution.ShouldBe(Utc(2026, 11, 30, 12, 0));
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_NothingMissed_FiresWithoutASkip()
    {
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 12, 0), _ => { });

        await ScheduleAsync(Now);

        var stored = await ReadAsync("hourly");
        (await CountJobsAsync()).ShouldBe(1);
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(0);
    }

    [TimedTheory]
    [InlineData(State.Enqueued)]
    [InlineData(State.Processing)]
    public async Task ScheduleRecurringJobsAsync_PreviousRunStillAlive_StartsNoSecondRunUntilItEnds(State previousState)
    {
        // One run alive at a time: the 12:00 occurrence waits while the 11:00 run is alive, and runs
        // when a pass finds the previous run ended inside the window.
        var previous = await SeedPreviousRunAsync("hourly", previousState);

        await ScheduleAsync(Now);
        (await CountJobsAsync()).ShouldBe(1);
        (await ReadAsync("hourly")).NextExecution.ShouldBe(Utc(2026, 11, 30, 12, 0));

        await EndJobAsync(previous);
        await ScheduleAsync(Now.AddSeconds(10));

        (await CountJobsAsync()).ShouldBe(2);
        (await ReadAsync("hourly")).NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_PreviousRunAlivePastTheWindow_SkipsTheOccurrenceItHeldBack()
    {
        var previous = await SeedPreviousRunAsync("hourly", State.Processing);
        await ScheduleAsync(Now);

        await EndJobAsync(previous);
        await ScheduleAsync(new DateTimeOffset(Utc(2026, 11, 30, 12, 5)));

        var stored = await ReadAsync("hourly");
        (await CountJobsAsync()).ShouldBe(1);
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(1);
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_TwoServersInTheSameTick_StartOneRun()
    {
        // A pass read the due definition and is held before its save; another server's pass runs it and
        // commits. The held save then finds the definition's version moved and saves nothing: one run.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 12, 0), _ => { });
        using var readByFirst = new SemaphoreSlim(0);
        using var firstMaySave = new SemaphoreSlim(0);
        var firstContext = _fixture.CreateContext();
        firstContext.SavingChanges += (_, _) =>
        {
            readByFirst.Release();
            firstMaySave.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
        };
        var first = TestTasks.CreateRecurringJobScheduler(firstContext, new FakeTimeProvider(Now));
        var firstPass = Task.Run(() => first.ScheduleRecurringJobsAsync(CancellationToken.None), Ct);
        (await readByFirst.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue();

        await ScheduleAsync(Now);

        firstMaySave.Release();
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => firstPass);
        var stored = await ReadAsync("hourly");
        (await CountJobsAsync()).ShouldBe(1);
        (await CountLogsAsync(stored.Id, skipped: false)).ShouldBe(1);
        stored.RunCount.ShouldBe(1);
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
    public async Task ScheduleRecurringJobsAsync_NextOccurrencePastEndAt_FiresAndEndsTheDefinition()
    {
        await SeedAsync("until", "0 * * * *", Utc(2026, 11, 30, 12, 0), x => x.EndAt = Utc(2026, 11, 30, 12, 30));

        await ScheduleAsync(Now);

        var stored = await ReadAsync("until");
        (await CountJobsAsync()).ShouldBe(1);
        stored.NextExecution.ShouldBeNull();
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_EndAtPassedDuringTheDowntime_EndsWithoutARun()
    {
        await SeedAsync("until", "0 * * * *", Utc(2026, 11, 30, 9, 0), x => x.EndAt = Utc(2026, 11, 30, 10, 30));

        await ScheduleAsync(Now);

        var stored = await ReadAsync("until");
        (await CountJobsAsync()).ShouldBe(0);
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(1);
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
    public async Task AddOrUpdateRecurringJob_SameScheduleWhileAnOccurrenceIsDue_KeepsItDue()
    {
        // An app restarting just after a due time registers before the scheduler's first pass: the
        // occurrence stays due, so that pass still runs it on time.
        var due = Utc(2026, 11, 30, 12, 0);
        await SeedAsync("hourly", "0 * * * *", due, _ => { });
        var publisher = new RecurringJobPublisher<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new FakeLockProvider());

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "hourly", "0 * * * *");

        (await ReadAsync("hourly")).NextExecution.ShouldBe(due);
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
            x.EndAt = Utc(2027, 1, 1, 0, 0);
            x.MaxRuns = 10;
            x.RunCount = 4;
        });
        var svc = new RecurringJobService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals);

        var detail = await svc.GetRecurringJob("morning");

        detail.ShouldNotBeNull();
        detail.TimeZone.ShouldBe(Zagreb.Id);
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

    // The 11:00 run of an hourly definition whose 12:00 occurrence is due, in the given state.
    private async Task<Guid> SeedPreviousRunAsync(string name, State state)
    {
        await SeedAsync(name, "0 * * * *", Utc(2026, 11, 30, 12, 0), _ => { });
        var ctx = _fixture.CreateContext();
        var recurringJobId = await ctx.Set<RecurringJob>()
            .Where(x => x.Name == name)
            .Select(x => x.Id)
            .FirstAsync(Ct);
        var job = new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = state,
            Type = typeof(UnitRequest).AssemblyQualifiedName,
            Message = "{}",
            CreateTime = Utc(2026, 11, 30, 11, 0),
            ScheduleTime = Utc(2026, 11, 30, 11, 0),
            Queue = "default",
        };
        ctx.Set<Job>().Add(job);
        ctx.Set<RecurringJobLog>().Add(new RecurringJobLog
        {
            RecurringJobId = recurringJobId,
            JobId = job.Id,
            CreatedAt = Utc(2026, 11, 30, 11, 0),
        });
        await ctx.SaveChangesAsync(Ct);

        return job.Id;
    }

    private async Task EndJobAsync(Guid jobId) =>
        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.CurrentState, State.Completed), Ct);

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

    private sealed class WarningLogger : ILogger<RecurringJobScheduler<TestContext>>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
