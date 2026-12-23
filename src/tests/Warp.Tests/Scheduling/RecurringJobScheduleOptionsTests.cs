using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Notifications;
using Warp.Core.Services;
using Warp.Dashboard;
using Warp.Dashboard.Endpoints;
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
    private const string ScheduledRunCreated = "Job {0} created for recurring job {1}";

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
    public async Task ScheduleRecurringJobsAsync_StoredZoneUnknownToThisServer_LogsAnErrorLeavesItDueAndFiresTheOther()
    {
        // A zone stored by a server on another OS: this server cannot read the cron, so it leaves that definition as
        // it is (due, for a server that has the zone) and schedules the others.
        await SeedAsync("elsewhere", "0 * * * *", Utc(2026, 11, 30, 12, 0), x => x.TimeZoneId = "Nowhere/Unknown_Zone");
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 12, 0), _ => { });
        var logger = new WarningLogger();
        var scheduler = TestTasks.CreateRecurringJobScheduler(_fixture.CreateContext(), new FakeTimeProvider(Now), logger: logger);

        await scheduler.ExecuteAsync(CancellationToken.None);

        var unknown = await ReadAsync("elsewhere");
        var other = await ReadAsync("hourly");
        logger.Errors.ShouldHaveSingleItem().ShouldContain("Nowhere/Unknown_Zone");
        unknown.NextExecution.ShouldBe(Utc(2026, 11, 30, 12, 0));
        (await CountLogsAsync(unknown.Id, skipped: false)).ShouldBe(0);
        (await CountLogsAsync(unknown.Id, skipped: true)).ShouldBe(0);
        (await CountLogsAsync(other.Id, skipped: false)).ShouldBe(1);
        (await CountJobsAsync()).ShouldBe(1);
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
    [InlineData(State.Scheduled)]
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
    public async Task ScheduleRecurringJobsAsync_PreviousRunWaitingForADelayedRetry_StartsNoSecondRun()
    {
        // The 11:00 run failed and its retry waits until 12:10 in Scheduled: it holds the definition.
        await SeedPreviousRunAsync("hourly", State.Scheduled, retryAt: Utc(2026, 11, 30, 12, 10));

        await ScheduleAsync(Now);

        (await CountJobsAsync()).ShouldBe(1);
        (await ReadAsync("hourly")).NextExecution.ShouldBe(Utc(2026, 11, 30, 12, 0));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_OlderRunAliveBehindANewerFinishedRun_StartsNoSecondRun()
    {
        // A manual trigger at 11:30 finished, but the 11:00 run is still processing behind its newer log row.
        await SeedPreviousRunAsync("hourly", State.Processing);
        await SeedRunAsync("hourly", State.Completed, Utc(2026, 11, 30, 11, 30), Utc(2026, 11, 30, 11, 30));

        await ScheduleAsync(Now);

        (await CountJobsAsync()).ShouldBe(2);
        (await ReadAsync("hourly")).NextExecution.ShouldBe(Utc(2026, 11, 30, 12, 0));
    }

    [TimedTheory]
    [InlineData(State.Enqueued)]
    [InlineData(State.Scheduled)]
    [InlineData(State.Processing)]
    public async Task TriggerRecurringJob_RunAlive_RefusesAndCreatesNoJob(State aliveState)
    {
        await SeedPreviousRunAsync("hourly", aliveState);
        var svc = new RecurringJobService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals);

        var refusal = await Should.ThrowAsync<RecurringJobRunInProgressException>(() => svc.TriggerRecurringJob("hourly"));

        refusal.Message.ShouldBe("A run of this recurring job is still in progress.");
        (await CountJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task TriggerRecurringJob_TwoAtOnce_StartOneRun()
    {
        // The first trigger found nothing alive and is held before its save; the second commits its run.
        // The held save then fails on the definition's Version, and its retry sees the run alive.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 13, 0), _ => { });
        using var checkedByFirst = new SemaphoreSlim(0);
        using var firstMaySave = new SemaphoreSlim(0);
        var held = 0;
        var firstContext = _fixture.CreateContext();
        firstContext.SavingChanges += (_, _) =>
        {
            if (Interlocked.Exchange(ref held, 1) == 0)
            {
                checkedByFirst.Release();
                firstMaySave.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
            }
        };
        var first = new RecurringJobService<TestContext>(firstContext, new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals);
        var second = new RecurringJobService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals);
        var firstTrigger = Task.Run(() => first.TriggerRecurringJob("hourly"), Ct);
        (await checkedByFirst.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue();

        await second.TriggerRecurringJob("hourly");

        firstMaySave.Release();
        await Should.ThrowAsync<RecurringJobRunInProgressException>(() => firstTrigger);
        (await CountJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task DisableRecurringJob_SchedulerFiresBetweenItsReadAndItsSave_EndsDisabled()
    {
        // The disable read the definition and is held before its save; a scheduler pass fires the due
        // occurrence, which claims the definition's Version. The held save conflicts, and the disable
        // reads again and wins over the firing.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 12, 0), _ => { });
        var context = _fixture.CreateContext();
        using var hold = new FirstSaveHold(context);
        var svc = new RecurringJobService<TestContext>(context, new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals);
        var disable = Task.Run(() => svc.DisableRecurringJob("hourly"), Ct);
        await hold.WaitUntilHeldAsync();
        await ScheduleAsync(Now);

        hold.Release();
        await disable;

        var stored = await ReadAsync("hourly");
        stored.DisabledAt.ShouldBe(Now.UtcDateTime);
        stored.LastExecution.ShouldBe(Utc(2026, 11, 30, 12, 0));
        (await CountJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task EnableRecurringJob_SchedulerPassesBetweenItsReadAndItsSave_EndsEnabled()
    {
        // A disabled definition's due occurrence is skipped by the pass, which still changes the
        // definition (its next occurrence) and so its Version. The held enable reads again and wins.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 12, 0), x => x.DisabledAt = Utc(2026, 11, 30, 9, 0));
        var context = _fixture.CreateContext();
        using var hold = new FirstSaveHold(context);
        var svc = new RecurringJobService<TestContext>(context, new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals);
        var enable = Task.Run(() => svc.EnableRecurringJob("hourly"), Ct);
        await hold.WaitUntilHeldAsync();
        await ScheduleAsync(Now);

        hold.Release();
        await enable;

        var stored = await ReadAsync("hourly");
        stored.DisabledAt.ShouldBeNull();
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(1);
    }

    [TimedFact]
    public async Task DeleteRecurringJob_SchedulerFiresBetweenItsReadAndItsSave_DeletesTheDefinition()
    {
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 12, 0), _ => { });
        var context = _fixture.CreateContext();
        using var hold = new FirstSaveHold(context);
        var svc = new RecurringJobService<TestContext>(context, new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals);
        var delete = Task.Run(() => svc.DeleteRecurringJob("hourly"), Ct);
        await hold.WaitUntilHeldAsync();
        await ScheduleAsync(Now);

        hold.Release();
        await delete;

        (await _fixture.CreateContext().Set<RecurringJob>().CountAsync(Ct)).ShouldBe(0);
        (await CountJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task DisableRecurringJob_VersionChangesBeforeEverySave_ThrowsTheConflictAfterTheLastAttempt()
    {
        // Another writer claims the definition before each of the disable's saves: after its last
        // attempt the conflict reaches the caller, as it did before the retry.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 13, 0), _ => { });
        var context = _fixture.CreateContext();
        var saves = 0;
        context.SavingChanges += (_, _) =>
        {
            saves++;
            _fixture.CreateContext().Set<RecurringJob>()
                .Where(x => x.Name == "hourly")
                .ExecuteUpdate(x => x.SetProperty(y => y.Version, Guid.NewGuid()));
        };
        var svc = new RecurringJobService<TestContext>(context, new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals);

        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => svc.DisableRecurringJob("hourly"));

        saves.ShouldBe(3);
        (await ReadAsync("hourly")).DisabledAt.ShouldBeNull();
    }

    [TimedFact]
    public async Task TriggerEndpoint_RunAlive_Returns409WithTheReason()
    {
        await SeedPreviousRunAsync("hourly", State.Processing);
        var fixture = _fixture;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddScoped<IRecurringJobService>(_ => new RecurringJobService<TestContext>(fixture.CreateContext(), new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals));
        await using var app = builder.Build();
        app.MapWarpApiEndpoints(new WarpDashboardOptions(), []);
        await app.StartAsync(Ct);
        using var client = app.GetDashboardTestClient();

        var response = await client.PostAsync($"/warp/api/recurring/{UrlSafeId.Encode("hourly")}/trigger", content: null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("detail").GetString().ShouldBe("A run of this recurring job is still in progress.");
        (await CountJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task RequeueJob_RecurringRunWhileAnotherRunIsAlive_IsRefusedAndLeavesItFailed()
    {
        await SeedPreviousRunAsync("hourly", State.Processing);
        var failed = await SeedRunAsync("hourly", State.Failed, Utc(2026, 11, 30, 10, 0), Utc(2026, 11, 30, 10, 0));
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        await Should.ThrowAsync<RecurringJobRunInProgressException>(() => svc.RequeueJob(failed));

        (await StateOfAsync(failed)).ShouldBe(State.Failed);
    }

    [TimedFact]
    public async Task RequeueJob_RecurringRunWithNoOtherRunAlive_RequeuesAndClaimsTheDefinition()
    {
        var failed = await SeedPreviousRunAsync("hourly", State.Failed);
        await SeedRunAsync("hourly", State.Completed, Utc(2026, 11, 30, 10, 0), Utc(2026, 11, 30, 10, 0));
        var before = (await ReadAsync("hourly")).Version;
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        await svc.RequeueJob(failed);

        (await StateOfAsync(failed)).ShouldBe(State.Enqueued);
        (await ReadAsync("hourly")).Version.ShouldNotBe(before);
    }

    [TimedFact]
    public async Task RequeueJob_TheAliveRunItself_Requeues()
    {
        // A run waiting in Scheduled is the definition's one alive run: requeueing it starts no second one.
        var scheduled = await SeedPreviousRunAsync("hourly", State.Scheduled, retryAt: Utc(2026, 11, 30, 13, 0));
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        await svc.RequeueJob(scheduled);

        (await StateOfAsync(scheduled)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_RecurringRuns_SkipsOnlyThoseThatWouldMakeASecondRunAlive()
    {
        // "held" has a run alive, so its failed run is skipped; "free" has two failed runs and none alive, so one is
        // requeued and the other skipped; a job that is no run is requeued as before.
        await SeedPreviousRunAsync("held", State.Processing);
        var heldFailed = await SeedRunAsync("held", State.Failed, Utc(2026, 11, 30, 10, 0), Utc(2026, 11, 30, 10, 0));
        await SeedAsync("free", "0 * * * *", Utc(2026, 11, 30, 13, 0), _ => { });
        var freeFirst = await SeedRunAsync("free", State.Failed, Utc(2026, 11, 30, 10, 0), Utc(2026, 11, 30, 10, 0));
        var freeSecond = await SeedRunAsync("free", State.Failed, Utc(2026, 11, 30, 11, 0), Utc(2026, 11, 30, 11, 0));
        var plain = await SeedPlainJobAsync(State.Failed);
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        var result = await svc.BulkRequeueJobs([heldFailed, freeFirst, freeSecond, plain]);

        result.Succeeded.ShouldBe(2);
        result.Skipped.ShouldBe(2);
        (await StateOfAsync(heldFailed)).ShouldBe(State.Failed);
        (await StateOfAsync(plain)).ShouldBe(State.Enqueued);
        new[] { await StateOfAsync(freeFirst), await StateOfAsync(freeSecond) }.Order().ShouldBe([State.Enqueued, State.Failed]);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_RecurringRunWithNoOtherRunAlive_RequeuesAndClaimsTheDefinition()
    {
        var failed = await SeedPreviousRunAsync("hourly", State.Failed);
        var before = (await ReadAsync("hourly")).Version;
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        var result = await svc.BulkRequeueJobs([failed]);

        result.Succeeded.ShouldBe(1);
        (await StateOfAsync(failed)).ShouldBe(State.Enqueued);
        (await ReadAsync("hourly")).Version.ShouldNotBe(before);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_DefinitionClaimLostOnce_RetriesTheChunkAndRequeues()
    {
        // The chunk's first save finds the definition's Version moved, as when a scheduler pass or a trigger claimed it
        // first, and fails on it. The chunk is run again from the lock and its save goes through.
        var failed = await SeedPreviousRunAsync("hourly", State.Failed);
        var before = (await ReadAsync("hourly")).Version;
        var context = _fixture.CreateContext();
        var lost = 0;
        context.SavingChanges += (_, _) =>
        {
            if (Interlocked.Exchange(ref lost, 1) == 0)
            {
                context.ChangeTracker.Entries<RecurringJob>().ShouldHaveSingleItem().Property(x => x.Version).OriginalValue = Guid.NewGuid();
            }
        };
        var svc = TestTasks.CreateJobCommandService(context, new FakeTimeProvider(Now));

        var result = await svc.BulkRequeueJobs([failed]);

        lost.ShouldBe(1);
        result.Succeeded.ShouldBe(1);
        result.Skipped.ShouldBe(0);
        (await StateOfAsync(failed)).ShouldBe(State.Enqueued);
        (await ReadAsync("hourly")).Version.ShouldNotBe(before);

        // One requeue row: the chunk's lost save wrote none. The seeded Created row is the run's own (#612).
        (await _fixture.CreateContext()
            .Set<JobLog>()
            .Where(x => x.JobId == failed)
            .CountAsync(x => x.EventType == "Requeued", Ct)).ShouldBe(1);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_ARefusedRunPassedTwice_CountsBothAsSkipped()
    {
        await SeedPreviousRunAsync("hourly", State.Processing);
        var failed = await SeedRunAsync("hourly", State.Failed, Utc(2026, 11, 30, 10, 0), Utc(2026, 11, 30, 10, 0));
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        var result = await svc.BulkRequeueJobs([failed, failed]);

        result.Succeeded.ShouldBe(0);
        result.Skipped.ShouldBe(2);
        (await StateOfAsync(failed)).ShouldBe(State.Failed);
    }

    [TimedFact]
    public async Task RequeueFailedJobsByType_ARefusedRecurringRun_EndsAndLeavesItFailed()
    {
        // The refused run stays Failed: the call must not pick it again round after round.
        await SeedPreviousRunAsync("hourly", State.Processing);
        var failed = await SeedRunAsync("hourly", State.Failed, Utc(2026, 11, 30, 10, 0), Utc(2026, 11, 30, 10, 0));
        var plain = await SeedPlainJobAsync(State.Failed);
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        var result = await svc.RequeueFailedJobsByType(typeof(UnitRequest).AssemblyQualifiedName!);

        result.Succeeded.ShouldBe(1);
        result.Skipped.ShouldBe(1);
        (await StateOfAsync(failed)).ShouldBe(State.Failed);
        (await StateOfAsync(plain)).ShouldBe(State.Enqueued);
    }

    [TimedTheory]
    [InlineData("Job {0} created for recurring job {1}")]
    [InlineData("Job {0} was created by a manual trigger of recurring job {1}")]
    [InlineData("Job {0} was created from recurring job {1}")]
    public async Task RequeueJob_RunWhoseHistoryRowWasTrimmedWhileAnotherRunIsAlive_IsRefused(string createdMessage)
    {
        // The history keeps about 100 rows a definition and a failed job never expires: an old failed run has lost its
        // row. Its Created log row still names the definition (each wording Warp has written: scheduler, trigger, and
        // the trigger before #487).
        await SeedPreviousRunAsync("hourly", State.Processing);
        var failed = await SeedRunWithoutHistoryAsync("hourly", State.Failed, createdMessage);
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        await Should.ThrowAsync<RecurringJobRunInProgressException>(() => svc.RequeueJob(failed));

        (await StateOfAsync(failed)).ShouldBe(State.Failed);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_RunWhoseHistoryRowWasTrimmedWhileAnotherRunIsAlive_SkipsIt()
    {
        await SeedPreviousRunAsync("hourly", State.Processing);
        var failed = await SeedRunWithoutHistoryAsync("hourly", State.Failed, ScheduledRunCreated);
        var plain = await SeedPlainJobAsync(State.Failed);
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        var result = await svc.BulkRequeueJobs([failed, plain]);

        result.Succeeded.ShouldBe(1);
        result.Skipped.ShouldBe(1);
        (await StateOfAsync(failed)).ShouldBe(State.Failed);
        (await StateOfAsync(plain)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RequeueJob_RunWhoseHistoryRowWasTrimmedWithNoOtherRunAlive_RequeuesItAndRecordsItInTheHistory()
    {
        // The requeued run is alive, and the scheduler and the trigger see a run only through its history row: without
        // one put back, the next firing would start a second run beside it.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 13, 0), _ => { });
        var failed = await SeedRunWithoutHistoryAsync("hourly", State.Failed, ScheduledRunCreated);
        var definition = await ReadAsync("hourly");
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        await svc.RequeueJob(failed);

        (await StateOfAsync(failed)).ShouldBe(State.Enqueued);
        (await ReadAsync("hourly")).Version.ShouldNotBe(definition.Version);
        var rows = await _fixture.CreateContext().Set<RecurringJobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == failed)
            .ToListAsync(Ct);
        rows.Count.ShouldBe(1);
        rows[0].RecurringJobId.ShouldBe(definition.Id);
        rows[0].CreatedAt.ShouldBe(Now.UtcDateTime);
    }

    [TimedFact]
    public async Task BulkRequeueJobs_RunWhoseHistoryRowWasTrimmedWithNoOtherRunAlive_RequeuesItAndRecordsItInTheHistory()
    {
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 13, 0), _ => { });
        var failed = await SeedRunWithoutHistoryAsync("hourly", State.Failed, ScheduledRunCreated);
        var definitionId = (await ReadAsync("hourly")).Id;
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        var result = await svc.BulkRequeueJobs([failed]);

        result.Succeeded.ShouldBe(1);
        (await StateOfAsync(failed)).ShouldBe(State.Enqueued);
        (await _fixture.CreateContext().Set<RecurringJobLog>()
            .Where(x => x.JobId == failed)
            .Select(x => x.RecurringJobId)
            .ToListAsync(Ct)).ShouldBe([definitionId]);
    }

    [TimedFact]
    public async Task RequeueJob_RunOfADeletedDefinition_RequeuesItWithNoHistoryRow()
    {
        // Nothing is left to hold one run alive for, and no history row can point to a definition that is gone.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 13, 0), _ => { });
        var failed = await SeedRunWithoutHistoryAsync("hourly", State.Failed, ScheduledRunCreated);
        await _fixture.CreateContext().Set<RecurringJob>()
            .Where(x => x.Name == "hourly")
            .ExecuteDeleteAsync(Ct);
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        await svc.RequeueJob(failed);

        (await StateOfAsync(failed)).ShouldBe(State.Enqueued);
        (await _fixture.CreateContext().Set<RecurringJobLog>().CountAsync(Ct)).ShouldBe(0);
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RequeueJob_RunStartedByWarpWhoseHistoryRowWasTrimmed_IsRefusedWhileAnotherRunIsAlive(bool scheduled)
    {
        // The Created log row the scheduler and the trigger write is what names the definition once the history row is
        // gone: this pins their wording to the requeue's reading of it.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 12, 0), _ => { });
        if (scheduled)
        {
            await ScheduleAsync(Now);
        }
        else
        {
            await new RecurringJobService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals).TriggerRecurringJob("hourly");
        }

        var run = await _fixture.CreateContext().Set<Job>()
            .Select(x => x.Id)
            .SingleAsync(Ct);
        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == run)
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.CurrentState, State.Failed), Ct);
        await _fixture.CreateContext().Set<RecurringJobLog>()
            .Where(x => x.JobId == run)
            .ExecuteDeleteAsync(Ct);
        await SeedRunAsync("hourly", State.Processing, Utc(2026, 11, 30, 12, 0), Utc(2026, 11, 30, 12, 0));
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now));

        await Should.ThrowAsync<RecurringJobRunInProgressException>(() => svc.RequeueJob(run));

        (await StateOfAsync(run)).ShouldBe(State.Failed);
    }

    [TimedFact]
    public async Task RequeueJob_ATriggerCommitsBetweenItsCheckAndItsSave_IsRefusedAndOneRunIsAlive()
    {
        SqliteSkip.When(_fixture, "The requeue's transaction holds SQLite's one write lock from its start, so no trigger can commit inside it; the other order is RequeueJob_CommitsWhileATriggerWaitsToSave_*.");

        // The requeue found nothing alive and is held before its save; a trigger commits a run. The held save fails
        // on the definition's Version, and the retry sees the trigger's run alive.
        var failed = await SeedPreviousRunAsync("hourly", State.Failed);
        var signal = new BarrierSignal();
        var held = 0;
        var requeueContext = _fixture.CreateContext();
        requeueContext.SavingChanges += (_, _) =>
        {
            if (Interlocked.Exchange(ref held, 1) == 0)
            {
                signal.Running.Release();
                signal.CanFinish.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
            }
        };
        var requeue = Task.Run(() => TestTasks.CreateJobCommandService(requeueContext, new FakeTimeProvider(Now)).RequeueJob(failed), Ct);
        (await signal.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue();

        await new RecurringJobService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals)
            .TriggerRecurringJob("hourly");

        signal.CanFinish.Release();
        await Should.ThrowAsync<RecurringJobRunInProgressException>(() => requeue);
        (await StateOfAsync(failed)).ShouldBe(State.Failed);
        (await CountAliveJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task RequeueJob_CommitsWhileATriggerWaitsToSave_TheTriggerIsRefusedAndOneRunIsAlive()
    {
        // The trigger found nothing alive and is held before its save; the requeue commits, claiming the definition.
        // The held save fails on the definition's Version, and the trigger's retry sees the requeued run alive.
        var failed = await SeedPreviousRunAsync("hourly", State.Failed);
        var signal = new BarrierSignal();
        var held = 0;
        var triggerContext = _fixture.CreateContext();
        triggerContext.SavingChanges += (_, _) =>
        {
            if (Interlocked.Exchange(ref held, 1) == 0)
            {
                signal.Running.Release();
                signal.CanFinish.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
            }
        };
        var trigger = Task.Run(
            () => new RecurringJobService<TestContext>(triggerContext, new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals).TriggerRecurringJob("hourly"),
            Ct);
        (await signal.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue();

        await TestTasks.CreateJobCommandService(_fixture.CreateContext(), new FakeTimeProvider(Now)).RequeueJob(failed);

        signal.CanFinish.Release();
        await Should.ThrowAsync<RecurringJobRunInProgressException>(() => trigger);
        (await StateOfAsync(failed)).ShouldBe(State.Enqueued);
        (await CountAliveJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task RequeueEndpoint_AnotherRunAlive_Returns409WithTheReason()
    {
        await SeedPreviousRunAsync("hourly", State.Processing);
        var failed = await SeedRunAsync("hourly", State.Failed, Utc(2026, 11, 30, 10, 0), Utc(2026, 11, 30, 10, 0));
        var fixture = _fixture;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddScoped(_ => TestTasks.CreateJobCommandService(fixture.CreateContext(), new FakeTimeProvider(Now)));
        await using var app = builder.Build();
        app.MapWarpApiEndpoints(new WarpDashboardOptions(), []);
        await app.StartAsync(Ct);
        using var client = app.GetDashboardTestClient();

        var response = await client.PostAsync($"/warp/api/jobs/{failed}/requeue", content: null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("detail").GetString().ShouldBe("A run of this recurring job is still in progress.");
        (await StateOfAsync(failed)).ShouldBe(State.Failed);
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
    public async Task AddOrUpdateRecurringJob_MaxRunsAndEndAtWithAnOffset_StoresThemWithEndAtInUtc()
    {
        var publisher = new RecurringJobPublisher<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new FakeLockProvider());
        var endAt = new DateTimeOffset(2026, 12, 31, 23, 0, 0, TimeSpan.FromHours(2));

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "bounded", "0 * * * *", new RecurringJobOptions { MaxRuns = 5, EndAt = endAt });

        var stored = await ReadAsync("bounded");
        stored.MaxRuns.ShouldBe(5);
        stored.EndAt.ShouldBe(Utc(2026, 12, 31, 21, 0));
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_EndAtExactlyOnTheNextOccurrence_KeepsThatOccurrence()
    {
        // The end is inclusive: an occurrence at the end instant still runs.
        var publisher = new RecurringJobPublisher<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new FakeLockProvider());

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "last", "0 * * * *", new RecurringJobOptions { EndAt = new DateTimeOffset(Utc(2026, 11, 30, 13, 0)) });

        (await ReadAsync("last")).NextExecution.ShouldBe(Utc(2026, 11, 30, 13, 0));
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_OnlyTheTimeZoneChanges_RecomputesThePendingOccurrenceInTheNewZone()
    {
        // Same cron, pending 09:00 UTC occurrence: a new zone is a new schedule, so 09:00 in Zagreb (08:00 UTC) is next.
        await SeedAsync("morning", "0 9 * * *", Utc(2026, 12, 1, 9, 0), _ => { });
        var publisher = new RecurringJobPublisher<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new FakeLockProvider());

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "morning", "0 9 * * *", new RecurringJobOptions { TimeZone = Zagreb });

        var stored = await ReadAsync("morning");
        stored.TimeZoneId.ShouldBe(Zagreb.Id);
        stored.NextExecution.ShouldBe(Utc(2026, 12, 1, 8, 0));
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

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_ExplicitUtcOnADefaultUtcDefinition_KeepsItDue()
    {
        // Stored as the default is: an explicit UTC is not a zone change, so the pending occurrence stays.
        var due = Utc(2026, 11, 30, 12, 0);
        await SeedAsync("hourly", "0 * * * *", due, _ => { });
        var publisher = new RecurringJobPublisher<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new FakeLockProvider());

        await publisher.AddOrUpdateRecurringJob(new UnitRequest(), "hourly", "0 * * * *", new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

        var stored = await ReadAsync("hourly");
        stored.TimeZoneId.ShouldBeNull();
        stored.NextExecution.ShouldBe(due);
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_TriggerCommitsBetweenItsReadAndItsSave_SavesOnASecondRead()
    {
        // Registration read the definition and is held before its save; a trigger commits a run, which
        // claims the definition's Version. The held save conflicts, and registration reads again.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 13, 0), _ => { });
        using var readByRegistration = new SemaphoreSlim(0);
        using var registrationMaySave = new SemaphoreSlim(0);
        var held = 0;
        var registrationContext = _fixture.CreateContext();
        registrationContext.SavingChanges += (_, _) =>
        {
            if (Interlocked.Exchange(ref held, 1) == 0)
            {
                readByRegistration.Release();
                registrationMaySave.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
            }
        };
        var publisher = new RecurringJobPublisher<TestContext>(registrationContext, new FakeTimeProvider(Now), new FakeLockProvider());
        var registration = Task.Run(() => publisher.AddOrUpdateRecurringJob(new UnitRequest(), "hourly", "30 * * * *"), Ct);
        (await readByRegistration.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue();
        await new RecurringJobService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals)
            .TriggerRecurringJob("hourly");

        registrationMaySave.Release();
        await registration;

        var stored = await ReadAsync("hourly");
        stored.Cron.ShouldBe("30 * * * *");
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 12, 30));
        (await CountJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task AddOrUpdateRecurringJob_ConflictOnAnotherEntityOfTheContext_PropagatesAndKeepsItsChange()
    {
        // The application's context holds a change to another definition, which someone else changed
        // meanwhile. That conflict is the application's: registration does not retry it, and does not
        // drop the application's change from its context.
        await SeedAsync("other", "0 * * * *", Utc(2026, 11, 30, 13, 0), _ => { });
        var applicationContext = _fixture.CreateContext();
        var other = await applicationContext.Set<RecurringJob>()
            .Where(x => x.Name == "other")
            .FirstAsync(Ct);
        other.Message = "{\"changed\":true}";
        await _fixture.CreateContext().Set<RecurringJob>()
            .Where(x => x.Name == "other")
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.Version, Guid.NewGuid()), Ct);
        var publisher = new RecurringJobPublisher<TestContext>(applicationContext, new FakeTimeProvider(Now), new FakeLockProvider());

        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => publisher.AddOrUpdateRecurringJob(new UnitRequest(), "hourly", "0 * * * *"));

        applicationContext.Entry(other).State.ShouldBe(EntityState.Modified);
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_TwoDueOneWithARunAlive_FiresOnlyTheOther()
    {
        // One alive check for the pass, decided per definition.
        await SeedPreviousRunAsync("held", State.Processing);
        await SeedAsync("free", "0 * * * *", Utc(2026, 11, 30, 12, 0), _ => { });

        await ScheduleAsync(Now);

        (await CountJobsAsync()).ShouldBe(2);
        (await ReadAsync("held")).NextExecution.ShouldBe(Utc(2026, 11, 30, 12, 0));
        (await ReadAsync("free")).LastExecution.ShouldBe(Utc(2026, 11, 30, 12, 0));
    }

    [TimedFact]
    public async Task GetRecurringJobs_EndedBesideActive_ListsTheActiveFirst()
    {
        await SeedAsync("a-ended", "0 * * * *", nextExecution: null, _ => { });
        await SeedAsync("b-active", "0 * * * *", Utc(2026, 11, 30, 13, 0), _ => { });
        var svc = new RecurringJobService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals);

        var page = await svc.GetRecurringJobs(new BaseListRequest { Page = 0, PageSize = 20 });

        page.Items.Select(x => x.Name).ShouldBe(["b-active", "a-ended"]);
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_RunAliveWhileTheDefinitionPassesItsEnd_RecordsTheMissedRunAndEnds()
    {
        // The 11:00 run waits for a retry until 14:00; the 12:00 occurrence is the last before EndAt 12:30.
        await SeedPreviousRunAsync("hourly", State.Scheduled, retryAt: Utc(2026, 11, 30, 14, 0));
        await _fixture.CreateContext().Set<RecurringJob>()
            .Where(x => x.Name == "hourly")
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.EndAt, Utc(2026, 11, 30, 12, 30)), Ct);

        await ScheduleAsync(new DateTimeOffset(2026, 11, 30, 13, 0, 10, TimeSpan.Zero));

        var stored = await ReadAsync("hourly");
        stored.NextExecution.ShouldBeNull();
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(1);
        (await CountJobsAsync()).ShouldBe(1);
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_OccurrencesAfterTheOneFiredInsideTheWindow_ArePassedOverQuietly()
    {
        // Every 30 s, found 45 s late: 12:00:00 runs; 12:00:30 is inside the on-time window, so it is passed over
        // without a Skipped row (a job runs at most once per pass), never run behind it.
        await SeedAsync("half-minute", "*/30 * * * * *", Utc(2026, 11, 30, 12, 0), _ => { });

        await ScheduleAsync(new DateTimeOffset(2026, 11, 30, 12, 0, 45, TimeSpan.Zero));

        var stored = await ReadAsync("half-minute");
        (await CountJobsAsync()).ShouldBe(1);
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(0);
        stored.NextExecution.ShouldBe(Utc(2026, 11, 30, 12, 1));
    }

    [TimedFact]
    public async Task ScheduleRecurringJobsAsync_CronTighterThanTheInterval_RunsOncePerPassWithoutSkipsOrWarnings()
    {
        // Every 5 s under the default 15 s pass, each run over before the next pass: one run per pass, and the
        // occurrences between passes are neither recorded nor reported.
        await SeedAsync("five-seconds", "*/5 * * * * *", Utc(2026, 11, 30, 12, 0), _ => { });
        var logger = new WarningLogger();

        foreach (var second in new[] { 1, 16, 31, 46 })
        {
            var scheduler = TestTasks.CreateRecurringJobScheduler(_fixture.CreateContext(), new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 12, 0, second, TimeSpan.Zero)), logger: logger);
            await scheduler.ExecuteAsync(CancellationToken.None);
            await scheduler.OnCommittedAsync(CancellationToken.None);
            await _fixture.CreateContext().Set<Job>()
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.CurrentState, State.Completed), Ct);
        }

        var stored = await ReadAsync("five-seconds");
        (await CountJobsAsync()).ShouldBe(4);
        (await CountLogsAsync(stored.Id, skipped: true)).ShouldBe(0);
        logger.Warnings.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task TriggerRecurringJob_HistoryLongerThanAStatementsParameterLimit_StillRuns()
    {
        // 2,200 finished runs, as when the history cleanup has not run: more ids than SQL Server takes as
        // separate parameters (2,100), so the check sends them as one.
        await SeedAsync("hourly", "0 * * * *", Utc(2026, 11, 30, 13, 0), _ => { });
        var ctx = _fixture.CreateContext();
        var recurringJobId = await ctx.Set<RecurringJob>()
            .Where(x => x.Name == "hourly")
            .Select(x => x.Id)
            .FirstAsync(Ct);
        var jobs = Enumerable.Range(0, 2_200)
            .Select(_ => new Job { Id = Guid.NewGuid(), Kind = JobKind.Job, CurrentState = State.Completed, Type = "t", Message = "{}", CreateTime = Now.UtcDateTime, ScheduleTime = Now.UtcDateTime, Queue = "default" })
            .ToList();
        ctx.Set<Job>().AddRange(jobs);
        ctx.Set<RecurringJobLog>().AddRange(jobs.Select(x => new RecurringJobLog { RecurringJobId = recurringJobId, JobId = x.Id, CreatedAt = Now.UtcDateTime }));
        await ctx.SaveChangesAsync(Ct);
        var svc = new RecurringJobService<TestContext>(_fixture.CreateContext(), new FakeTimeProvider(Now), new NullNotificationTransport(), TestTasks.NullSignals);

        await svc.TriggerRecurringJob("hourly");

        (await CountJobsAsync()).ShouldBe(2_201);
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
    private async Task<Guid> SeedPreviousRunAsync(string name, State state, DateTime? retryAt = null)
    {
        await SeedAsync(name, "0 * * * *", Utc(2026, 11, 30, 12, 0), _ => { });

        return await SeedRunAsync(name, state, retryAt ?? Utc(2026, 11, 30, 11, 0), Utc(2026, 11, 30, 11, 0));
    }

    private async Task<Guid> SeedRunAsync(string name, State state, DateTime scheduleTime, DateTime loggedAt)
    {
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
            CreateTime = loggedAt,
            ScheduleTime = scheduleTime,
            Queue = "default",
        };
        ctx.Set<Job>().Add(job);
        ctx.Set<JobLog>().Add(CreatedLog(job.Id, recurringJobId, ScheduledRunCreated, loggedAt));
        ctx.Set<RecurringJobLog>().Add(new RecurringJobLog
        {
            RecurringJobId = recurringJobId,
            JobId = job.Id,
            CreatedAt = loggedAt,
        });
        await ctx.SaveChangesAsync(Ct);

        return job.Id;
    }

    // A run of the definition whose history row the cleanup trimmed: the job and its Created log row, as Warp wrote it.
    private async Task<Guid> SeedRunWithoutHistoryAsync(string name, State state, string createdMessage)
    {
        var ctx = _fixture.CreateContext();
        var recurringJobId = await ctx.Set<RecurringJob>()
            .Where(x => x.Name == name)
            .Select(x => x.Id)
            .FirstAsync(Ct);
        var loggedAt = Utc(2026, 11, 20, 8, 0);
        var job = new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = state,
            Type = typeof(UnitRequest).AssemblyQualifiedName,
            Message = "{}",
            CreateTime = loggedAt,
            ScheduleTime = loggedAt,
            Queue = "default",
        };
        ctx.Set<Job>().Add(job);
        ctx.Set<JobLog>().Add(CreatedLog(job.Id, recurringJobId, createdMessage, loggedAt));
        await ctx.SaveChangesAsync(Ct);

        return job.Id;
    }

    private static JobLog CreatedLog(Guid jobId, int recurringJobId, string createdMessage, DateTime loggedAt) =>
        new()
        {
            JobId = jobId,
            EventType = JobLogEventTypes.Created,
            Timestamp = loggedAt,
            Level = "Information",
            Message = string.Format(CultureInfo.InvariantCulture, createdMessage, jobId, recurringJobId),
        };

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

    private async Task<Guid> SeedPlainJobAsync(State state)
    {
        var ctx = _fixture.CreateContext();
        var job = new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = state,
            Type = typeof(UnitRequest).AssemblyQualifiedName,
            Message = "{}",
            CreateTime = Utc(2026, 11, 30, 9, 0),
            ScheduleTime = Utc(2026, 11, 30, 9, 0),
            Queue = "default",
        };
        ctx.Set<Job>().Add(job);
        await ctx.SaveChangesAsync(Ct);

        return job.Id;
    }

    private async Task<State> StateOfAsync(Guid jobId) =>
        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == jobId)
            .Select(x => x.CurrentState)
            .FirstAsync(Ct);

    private async Task<int> CountAliveJobsAsync() =>
        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.CurrentState == State.Enqueued || x.CurrentState == State.Scheduled || x.CurrentState == State.Processing)
            .CountAsync(Ct);

    private async Task<int> CountJobsAsync() =>
        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Kind == JobKind.Job)
            .CountAsync(Ct);

    private async Task<int> CountLogsAsync(int recurringJobId, bool skipped) =>
        await _fixture.CreateContext().Set<RecurringJobLog>()
            .Where(x => x.RecurringJobId == recurringJobId)
            .Where(x => x.Skipped == skipped)
            .CountAsync(Ct);

    // Holds the context's first save, after the command's read, until released; later saves go through.
    private sealed class FirstSaveHold : IDisposable
    {
        private readonly SemaphoreSlim _held = new(0);
        private readonly SemaphoreSlim _maySave = new(0);
        private int _saves;

        public FirstSaveHold(DbContext context) =>
            context.SavingChanges += (_, _) =>
            {
                if (Interlocked.Increment(ref _saves) == 1)
                {
                    _held.Release();
                    _maySave.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
                }
            };

        public async Task WaitUntilHeldAsync() => (await _held.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue();

        public void Release() => _maySave.Release();

        public void Dispose()
        {
            _held.Dispose();
            _maySave.Dispose();
        }
    }

    private sealed class WarningLogger : ILogger<RecurringJobScheduler<TestContext>>
    {
        public List<string> Warnings { get; } = [];

        public List<string> Errors { get; } = [];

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

            if (logLevel == LogLevel.Error)
            {
                Errors.Add(formatter(state, exception));
            }
        }
    }
}
