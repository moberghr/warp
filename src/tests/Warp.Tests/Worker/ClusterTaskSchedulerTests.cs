using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Events;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.Observability;
using Warp.Tests.TestData.Handlers;
using Warp.Worker.Services;

namespace Warp.Tests.Worker;

/// <summary>
/// The cluster task scheduler (rule 6.23): one server per tick runs a cluster-wide task, an idle task
/// backs off, a signal reruns a task already running here, and a run that loses its lease stops. Passes are driven one at a time and runs
/// are pinned with <see cref="BarrierSignal"/>, so nothing waits on the clock.
/// </summary>
[GenerateDatabaseTests]
public abstract class ClusterTaskSchedulerTestsBase : IAsyncLifetime
{
    private const string TaskLockKey = "warp:test-cluster-task";

    private readonly IDatabaseFixture _fixture;

    protected ClusterTaskSchedulerTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // What the SQLite one-writer skips above leave: two servers on one file, the gate in play as UseSqlite() wires it.
    // The second server's claim waits on the gate behind the first server's run (no thread held), and once the run
    // commits it finds the task leased and does not run it.
    [TimedFact]
    public async Task PassAsync_SecondServerOnTheSqliteFileWhileTheTaskRuns_WaitsWithoutRunningItOrThrowing()
    {
        Assert.SkipUnless(_fixture is SqliteClassFixture, "SQLite's write gate; the other databases claim beside a running task (PassAsync_TwoServersAndOneDueTask_OnlyOneRunsIt)");

        var task = new PinnedTask(TimeSpan.FromHours(1));
        using var first = await BuildAsync([task], TimeSpan.Zero, gated: true);
        using var second = await BuildAsync([task], TimeSpan.Zero, gated: true);
        await first.PassAsync(Ct);
        (await task.Barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the first server did not run the task");
        var running = first.RunningTask(PinnedTask.TaskName) ?? throw new InvalidOperationException("the first server is not running the task");

        // Act
        var passing = second.PassAsync(Ct);

        // Assert
        passing.IsCompleted.ShouldBeFalse("the second server's claim waits on the gate behind the run's transaction");
        task.Barrier.CanFinish.Release();
        await running;
        await passing;
        task.Runs.ShouldBe(1);
        second.RunningTask(PinnedTask.TaskName).ShouldBeNull();
    }

    [TimedFact]
    public async Task PassAsync_TwoServersAndOneDueTask_OnlyOneRunsIt()
    {
        SqliteSkip.When(_fixture, "one writer: a running task holds the database's write lock in ServerTaskRunner's transaction, so the second server's claim waits for the first server's run to end and fails SQLITE_BUSY");

        var task = new PinnedTask(TimeSpan.FromHours(1));
        using var first = await BuildAsync(task);
        using var second = await BuildAsync(task);

        // Act: the first server claims and starts it; the second passes while it runs.
        await first.PassAsync(Ct);
        (await task.Barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the first server did not run the task");
        await second.PassAsync(Ct);
        var running = first.RunningTask(PinnedTask.TaskName) ?? throw new InvalidOperationException("the first server is not running the task");
        task.Barrier.CanFinish.Release();
        await running;

        // Assert
        task.Runs.ShouldBe(1);
        second.RunningTask(PinnedTask.TaskName).ShouldBeNull();
    }

    [TimedFact]
    public async Task PassAsync_TaskThatKeepsFindingNothing_StaysOnItsInterval()
    {
        // No idle backoff: an idle task is claimed every interval, and its lease lapses as it falls due.
        var task = new IdleTask(TimeSpan.FromSeconds(10));
        using var scheduler = await BuildAsync(task);

        // Act: two idle runs in a row.
        await RunOnceAsync(scheduler, IdleTask.TaskName);
        await MakeDueAsync(scheduler, IdleTask.TaskName);
        await RunOnceAsync(scheduler, IdleTask.TaskName);

        // Assert: the second claim moved the next run one interval out, and the lease ends with it.
        task.Runs.ShouldBe(2);
        var row = await ReadAsync(IdleTask.TaskName);
        var fromClaim = row.NextRunAt - row.ClaimedAt!.Value;
        fromClaim.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(5));
        fromClaim.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(15));
        row.LeaseUntil.ShouldBe(row.NextRunAt);
    }

    [TimedFact]
    public async Task PassAsync_EveryTaskClaimedByThePass_SleepsUntilTheNextOneIsDue()
    {
        // Tasks share due times, so one pass claims them all; an idle run wakes nobody, so the pass itself
        // must return the next due time. It slept the one-minute maximum, and a 10 s task ran once a minute.
        var task = new IdleTask(TimeSpan.FromSeconds(10));
        using var scheduler = await BuildAsync(task);

        // Act
        var sleep = await scheduler.PassAsync(Ct);

        // Assert
        sleep.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(15));
        sleep.ShouldBeGreaterThan(TimeSpan.FromSeconds(4));
        await (scheduler.RunningTask(IdleTask.TaskName) ?? Task.CompletedTask);
    }

    [TimedFact]
    public async Task RunningTask_IdleRunThatWritesNothing_DoesNotWakeTheLoop()
    {
        // A run that wrote no completion still holds its lease, so a pass right after it could claim
        // nothing; waking for one doubled the idle claim statements. The first idle run records itself, and
        // the next within a minute writes nothing.
        var task = new IdleTask(TimeSpan.FromSeconds(10));
        using var scheduler = await BuildAsync(task);
        await RunOnceAsync(scheduler, IdleTask.TaskName);
        await MakeDueAsync(scheduler, IdleTask.TaskName);
        var before = scheduler.Wakes;

        // Act
        await RunOnceAsync(scheduler, IdleTask.TaskName);

        // Assert
        task.Runs.ShouldBe(2);
        scheduler.Wakes.ShouldBe(before);
    }

    [TimedFact]
    public async Task RunningTask_IdleRunThatOnlyRecordsItself_DoesNotWakeTheLoop()
    {
        // An idle run records itself on the row once a minute (here: the first run). That completion frees
        // the lease but leaves the next run where the claim put it, so a claim right after it found nothing:
        // about twelve empty claims a minute on an idle server, one per task at the minute's tick (#353).
        var task = new IdleTask(TimeSpan.FromSeconds(10));
        using var scheduler = await BuildAsync(task);
        var before = scheduler.Wakes;

        // Act
        await RunOnceAsync(scheduler, IdleTask.TaskName);

        // Assert: recorded, not woken, and the next pass sleeps until the next tick without asking again.
        task.Runs.ShouldBe(1);
        var row = await ReadAsync(IdleTask.TaskName);
        row.LastRunAt.ShouldNotBeNull();
        row.LeaseUntil.ShouldBeNull();
        scheduler.Wakes.ShouldBe(before);
        (await scheduler.PassAsync(Ct)).ShouldBeGreaterThan(TimeSpan.FromSeconds(4), "the pass after it should sleep until the next tick");
    }

    [TimedFact]
    public async Task RunningTask_WorkThatEmptiedWhatItDrains_WaitsForTheNextTick()
    {
        // A drain that did work and emptied its table (IReportsBacklog false) is not rerun at once: under a steady
        // trickle of new rows it ran back to back, folding a few rows a run.
        var task = new DrainingTask(TimeSpan.FromSeconds(10), backlogRemains: false);
        using var scheduler = await BuildAsync(task);
        await RunOnceAsync(scheduler, DrainingTask.TaskName);

        // Act: the pass right after it.
        await RunOnceAsync(scheduler, DrainingTask.TaskName);

        // Assert: the work is recorded, and the task was not claimed again before its next tick.
        task.Runs.ShouldBe(1);
        (await ReadAsync(DrainingTask.TaskName)).LastRunAt.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task RunningTask_WorkThatStoppedAtItsCap_RunsAgainAtOnce()
    {
        // More rows are known to wait (IReportsBacklog true), so the drain goes on without waiting out the interval.
        var task = new DrainingTask(TimeSpan.FromSeconds(10), backlogRemains: true);
        using var scheduler = await BuildAsync(task);
        await RunOnceAsync(scheduler, DrainingTask.TaskName);

        // Act
        await RunOnceAsync(scheduler, DrainingTask.TaskName);

        // Assert
        task.Runs.ShouldBe(2);
    }

    [TimedFact]
    public async Task PassAsync_SignalOnAnotherServerAfterAnIdleScheduledRun_RunsTheTaskThereAtOnce()
    {
        // Two servers, signals in-process only. The first wins the tick and finds nothing; a job then
        // finishes on the second. The first's lease runs to the next tick, and a held lease turns the
        // second's signal into a request nobody reads before then: the idle run has to free it. The first
        // idle run records itself (a completion either way), so the case is the second one.
        var task = new SignaledTask(TimeSpan.FromHours(1));
        using var first = await BuildAsync(task);
        using var second = await BuildAsync(task);
        await RunOnceAsync(first, SignaledTask.TaskName);
        await MakeDueAsync(first, SignaledTask.TaskName);
        await RunOnceAsync(first, SignaledTask.TaskName);
        task.Runs.ShouldBe(2);

        // Act
        second.Signal(SignaledTask.TaskName);
        await RunOnceAsync(second, SignaledTask.TaskName);

        // Assert: run on the second server, although the first claimed the task until an hour from now.
        task.Runs.ShouldBe(3);
    }

    [TimedFact]
    public async Task RunningTask_IdleRunOfASignalTaskThatOnlyFreesItsLease_DoesNotWakeTheLoop()
    {
        // The release leaves the task due when it was, so a claim right after it would find nothing:
        // the idle run of a signal task costs its one release, not a release and a claim.
        var task = new SignaledTask(TimeSpan.FromSeconds(10));
        using var scheduler = await BuildAsync(task);
        await AddServerAsync();
        await RunOnceAsync(scheduler, SignaledTask.TaskName);
        await MakeDueAsync(scheduler, SignaledTask.TaskName);
        var before = scheduler.Wakes;

        // Act
        await RunOnceAsync(scheduler, SignaledTask.TaskName);

        // Assert
        task.Runs.ShouldBe(2);
        scheduler.Wakes.ShouldBe(before);
        (await ReadAsync(SignaledTask.TaskName)).LeaseUntil.ShouldBeNull();
        (await scheduler.PassAsync(Ct)).ShouldBeGreaterThan(TimeSpan.FromSeconds(4), "the pass after it should sleep until the next tick");
    }

    [TimedFact]
    public async Task RunningTask_IdleRunOfASignalTaskOnALoneServer_KeepsItsLease()
    {
        // The release is only for another server's signal; with no other server alive nobody else can claim
        // the task, so the idle run writes nothing (the idle benchmark read the release as +6% statements).
        var task = new SignaledTask(TimeSpan.FromSeconds(10));
        using var scheduler = await BuildAsync(task);
        await RunOnceAsync(scheduler, SignaledTask.TaskName);
        await MakeDueAsync(scheduler, SignaledTask.TaskName);

        // Act
        await RunOnceAsync(scheduler, SignaledTask.TaskName);

        // Assert: still leased to the next tick, and a signal here still runs it at once.
        task.Runs.ShouldBe(2);
        (await ReadAsync(SignaledTask.TaskName)).LeaseUntil.ShouldNotBeNull();
        scheduler.Signal(SignaledTask.TaskName);
        await RunOnceAsync(scheduler, SignaledTask.TaskName);
        task.Runs.ShouldBe(3);
    }

    [TimedFact]
    public async Task PassAsync_RunClaimedOnItsSchedule_TellsTheTaskItIsAScheduledRun()
    {
        // The Orchestrator sweeps every parent on a run its schedule started (rule 6.11), and only checks
        // the named parents on a run a signal started.
        var task = new ScheduleAwareTask();
        using var scheduler = await BuildAsync(task);

        // Act: the first run is the claim's (due at once); the second a signal's.
        await RunOnceAsync(scheduler, ScheduleAwareTask.TaskName);
        scheduler.Signal(ScheduleAwareTask.TaskName);
        await RunOnceAsync(scheduler, ScheduleAwareTask.TaskName);

        // Assert
        task.Runs.ShouldBe([true, false]);
    }

    [TimedFact]
    public async Task PassAsync_MoreTimerTasksDueThanSlots_RunsTwoAtATime()
    {
        SqliteSkip.When(_fixture, "one writer: each run holds the database's write lock in ServerTaskRunner's transaction, so a second timer task's BEGIN waits for the first and two never run at once");

        // Arrange: three timer-only tasks fall due together (the grid makes them), pinned in their run. Run all at
        // once, each held a connection of its own and the pool kept them; two slots is the cap.
        var barrier = new BarrierSignal();
        var tasks = new[] { new SlotTask("slot-a", barrier), new SlotTask("slot-b", barrier), new SlotTask("slot-c", barrier) };
        using var scheduler = await BuildAsync(tasks, TimeSpan.Zero);

        try
        {
            // Act
            await scheduler.PassAsync(Ct);

            // Assert: two run, the third waits for a slot, and runs once one frees.
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the first task did not start");
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the second task did not start");
            (await barrier.Running.WaitAsync(TimeSpan.FromMilliseconds(300), Ct)).ShouldBeFalse("a third timer task ran beside two");

            barrier.CanFinish.Release();
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the third task did not run once a slot freed");
        }
        finally
        {
            barrier.CanFinish.Release(3);
            foreach (var task in tasks)
            {
                if (scheduler.RunningTask(task.Name) is { } running)
                {
                    await running;
                }
            }
        }

        tasks.Sum(x => x.Runs).ShouldBe(3);
    }

    [TimedFact]
    public async Task PassAsync_TimerSlotsFull_SignalDrivenTaskStillRuns()
    {
        SqliteSkip.When(_fixture, "one writer: a running task holds the database's write lock in ServerTaskRunner's transaction, so the timer tasks pinned in their runs block every other task's BEGIN; two never hold slots at once");

        // Arrange: both timer slots held by pinned runs, and a signal-driven task (the Orchestrator's kind) due.
        var barrier = new BarrierSignal();
        var pinned = new[] { new SlotTask("slot-a", barrier), new SlotTask("slot-b", barrier) };
        var signaled = new SignaledTask(TimeSpan.FromHours(1));
        using var scheduler = await BuildAsync([.. pinned, signaled], TimeSpan.Zero);

        try
        {
            // Act
            await scheduler.PassAsync(Ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the first timer task did not start");
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the second timer task did not start");

            // Assert: it is on the job path and does not wait for a timer slot.
            (await signaled.Ran.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the signal-driven task waited behind the timer tasks");
        }
        finally
        {
            barrier.CanFinish.Release(2);
            foreach (var task in pinned)
            {
                if (scheduler.RunningTask(task.Name) is { } running)
                {
                    await running;
                }
            }
        }
    }

    [TimedFact]
    public async Task PassAsync_TimerSlotsFull_RecurringSchedulerStillRuns()
    {
        SqliteSkip.When(_fixture, "one writer: a running task holds the database's write lock in ServerTaskRunner's transaction, so the timer tasks pinned in their runs block every other task's BEGIN; two never hold slots at once");

        // Arrange: both timer slots held by pinned runs, and a timer-only task with the recurring
        // scheduler's flag due: a late pass of it loses runs, so it does not wait for a slot.
        var barrier = new BarrierSignal();
        var pinned = new[] { new SlotTask("slot-a", barrier), new SlotTask("slot-b", barrier) };
        var onTime = new TimerOnlyTask("on-time");
        using var scheduler = await BuildAsync([.. pinned, onTime], TimeSpan.Zero, skipsTimerSlot: onTime.Name);

        try
        {
            // Act
            await scheduler.PassAsync(Ct);
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the first timer task did not start");
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the second timer task did not start");

            // Assert
            (await onTime.Ran.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the task waited for a timer slot");
        }
        finally
        {
            barrier.CanFinish.Release(2);
            foreach (var task in pinned)
            {
                if (scheduler.RunningTask(task.Name) is { } running)
                {
                    await running;
                }
            }
        }
    }

    [TimedFact]
    public void From_RecurringJobScheduler_SkipsTheTimerSlotAndNoOtherTaskDoes()
    {
        ServerTaskInfo.From(TestTasks.CreateRecurringJobScheduler(_fixture.CreateContext(), TimeProvider.System)).SkipsTimerSlot.ShouldBeTrue();
        ServerTaskInfo.From(new SlotTask("slot-a", new BarrierSignal())).SkipsTimerSlot.ShouldBeFalse();
    }

    [TimedFact]
    public async Task PassAsync_SignalWhileTheTaskRunsHere_RunsItAgainRightAfter()
    {
        var task = new PinnedTask(TimeSpan.FromHours(1));
        using var scheduler = await BuildAsync(task);
        await scheduler.PassAsync(Ct);
        (await task.Barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the task did not start");

        // Act: a signal arrives while it runs, then the run ends.
        scheduler.Signal(PinnedTask.TaskName);
        await scheduler.PassAsync(Ct);
        task.Barrier.CanFinish.Release();
        await (scheduler.RunningTask(PinnedTask.TaskName) ?? Task.CompletedTask);
        task.Barrier.CanFinish.Release();
        await scheduler.PassAsync(Ct);
        await (scheduler.RunningTask(PinnedTask.TaskName) ?? Task.CompletedTask);

        // Assert: run again although its next scheduled run is an hour away.
        task.Runs.ShouldBe(2);
    }

    [TimedFact]
    public async Task PassAsync_SignalsElsewhereWhileASignaledRunHolds_FoldIntoOneRerun()
    {
        // A run a signal started holds its lease for the rest of the signal interval (rule 6.18): a
        // signal on another server meanwhile is a run request, not a second run, and the completion
        // written when the hold ends turns it into one rerun.
        var clock = new TimerWatchingTimeProvider();
        var task = new SignaledTask(TimeSpan.FromHours(1));
        using var first = await BuildAsync([task], TimeSpan.FromMinutes(30), clock);
        using var second = await BuildAsync([task], TimeSpan.FromMinutes(30), clock);
        first.Signal(SignaledTask.TaskName);
        await first.PassAsync(Ct);
        (await task.Ran.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the signal did not run the task");
        (await clock.WaitForTimerAsync(x => x > TimeSpan.FromMinutes(25), Ct)).ShouldBeTrue("the run did not hold");

        // Act
        second.Signal(SignaledTask.TaskName);
        await second.PassAsync(Ct);

        // Assert: one run, the lease still held, the request on the row.
        task.Runs.ShouldBe(1);
        second.RunningTask(SignaledTask.TaskName).ShouldBeNull();
        var held = await ReadAsync(SignaledTask.TaskName);
        held.LeaseUntil.ShouldNotBeNull();
        held.RunRequestedAt.ShouldNotBeNull();

        // Assert: when the hold ends the completion makes the task due, and the next pass reruns it.
        clock.Advance(TimeSpan.FromMinutes(30));
        await (first.RunningTask(SignaledTask.TaskName) ?? Task.CompletedTask);
        await RunOnceAsync(first, SignaledTask.TaskName);
        task.Runs.ShouldBe(2);
    }

    [TimedFact]
    public async Task PassAsync_RunOnSchedule_DoesNotHold()
    {
        // Only a run a signal started holds: a scheduled run of a task with signals ends at once.
        var clock = new TimerWatchingTimeProvider();
        var task = new SignaledTask(TimeSpan.FromHours(1));
        using var scheduler = await BuildAsync([task], TimeSpan.FromMinutes(30), clock);

        // Act
        await RunOnceAsync(scheduler, SignaledTask.TaskName);

        // Assert
        task.Runs.ShouldBe(1);
        clock.Timers.ShouldNotContain(x => x > TimeSpan.FromMinutes(25));
    }

    [TimedFact]
    public async Task RunningTask_AnotherServerTakesTheLease_TheRunIsCancelled()
    {
        SqliteSkip.When(_fixture, "one writer: a running task holds the database's write lock in ServerTaskRunner's transaction, so no other server can write the takeover while the run is open");

        // A run that stalled past its lease must stop once another server has taken the task, or the
        // task would run on two servers at once. The lease is renewed every third of the interval.
        var task = new PinnedTask(TimeSpan.FromSeconds(3));
        using var scheduler = await BuildAsync(task);
        await scheduler.PassAsync(Ct);
        (await task.Barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the task did not start");

        // Act
        await using (var ctx = _fixture.CreateContext())
        {
            await ctx.Set<ClusterTask>()
                .Where(x => x.Name == PinnedTask.TaskName)
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.ClaimedBy, Guid.NewGuid()), Ct);
        }

        // Assert
        await (scheduler.RunningTask(PinnedTask.TaskName) ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        task.Cancelled.ShouldBeTrue();
    }

    [TimedFact]
    public async Task RunningTask_RunEndsWhileTheRenewalWaits_RaisesNoException()
    {
        // Every run ends by stopping its lease renewal, nearly always while the renewal waits for its next
        // tick. That wait threw a TaskCanceledException at the end of every server-task run on every server.
        // The marker flows into the run through the execution context, so the other provider's copy of this
        // class, running at the same time, is not counted.
        var task = new IdleTask(TimeSpan.FromHours(1));
        using var scheduler = await BuildAsync(task);
        var thrown = new ConcurrentQueue<Exception>();
        var marker = new AsyncLocal<bool>();
        void OnFirstChance(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            // The thread's own stack: an exception's StackTrace holds only the throwing frame at first chance.
            if (marker.Value && new System.Diagnostics.StackTrace(1, false).ToString().Contains(nameof(ClusterTaskScheduler<TestContext>), StringComparison.Ordinal))
            {
                thrown.Enqueue(e.Exception);
            }
        }

        AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
        try
        {
            // Act
            marker.Value = true;
            await RunOnceAsync(scheduler, IdleTask.TaskName);
        }
        finally
        {
            marker.Value = false;
            AppDomain.CurrentDomain.FirstChanceException -= OnFirstChance;
        }

        // Assert
        task.Runs.ShouldBe(1);
        thrown.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task RunningTask_ARenewalFails_LogsAWarningAndTheNextRenewalStillRuns()
    {
        SqliteSkip.When(_fixture, "one writer: a running task holds the database's write lock in ServerTaskRunner's transaction, so the run's own lease renewal, on a second connection, waits for the run to end");

        // A failed renewal is retried at the next one (rule 6.23): one transient failure used to end the
        // renewals for the rest of the run. The lease is renewed every third of the interval, here every second.
        var clock = new TimerWatchingTimeProvider();
        var logs = new CapturingLoggerProvider();
        var renewals = new RenewalHook { FailFirst = true };
        var task = new PinnedTask(TimeSpan.FromSeconds(3));
        using var scheduler = await BuildAsync([task], TimeSpan.Zero, clock, renewals, logs);
        await scheduler.PassAsync(Ct);
        (await task.Barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the task did not start");
        var running = scheduler.RunningTask(PinnedTask.TaskName) ?? throw new InvalidOperationException("the task is not running");

        try
        {
            // Act: the first renewal fails, the second goes through.
            (await clock.WaitForTimerAsync(x => x == TimeSpan.FromSeconds(1), Ct)).ShouldBeTrue("the renewal did not start waiting");
            clock.Advance(TimeSpan.FromSeconds(1));
            (await clock.WaitForTimerAsync(x => x == TimeSpan.FromSeconds(1), Ct)).ShouldBeTrue("the renewals stopped after a failure");
            clock.Advance(TimeSpan.FromSeconds(1));

            // Assert
            (await renewals.Renewed.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the renewal after the failure did not run");
            renewals.Calls.ShouldBe(2);
            task.Cancelled.ShouldBeFalse();
            logs.Logs.ShouldContain(x => x.Level == LogLevel.Warning && x.Message.StartsWith("Failed to renew the lease", StringComparison.Ordinal));
        }
        finally
        {
            task.Barrier.CanFinish.Release();
            await running;
        }

        task.Cancelled.ShouldBeFalse();
    }

    [TimedFact]
    public async Task RunningTask_RunEndsWhileARenewalIsInFlight_LogsNoWarning()
    {
        // A renewal statement cancelled by the end of the run fails as the provider reports it: SQL Server
        // throws a SqlException ("Operation cancelled by user", #366), not an OperationCanceledException. Once
        // the run has ended a failed renewal no longer matters, whatever the exception.
        var clock = new TimerWatchingTimeProvider();
        var logs = new CapturingLoggerProvider();
        var renewals = new RenewalHook { HangUntilCancelled = true };
        var task = new PinnedTask(TimeSpan.FromSeconds(3));
        using var scheduler = await BuildAsync([task], TimeSpan.Zero, clock, renewals, logs);
        await scheduler.PassAsync(Ct);
        (await task.Barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the task did not start");
        var running = scheduler.RunningTask(PinnedTask.TaskName) ?? throw new InvalidOperationException("the task is not running");
        (await clock.WaitForTimerAsync(x => x == TimeSpan.FromSeconds(1), Ct)).ShouldBeTrue("the renewal did not start waiting");
        clock.Advance(TimeSpan.FromSeconds(1));
        (await renewals.Started.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the renewal statement did not start");

        // Act
        task.Barrier.CanFinish.Release();
        await running;

        // Assert
        task.Runs.ShouldBe(1);
        logs.Logs.ShouldNotContain(x => x.Level >= LogLevel.Warning);
    }

    [TimedFact]
    public async Task RunAsync_DisposedWhileWaitingThenStopped_Ends()
    {
        // A host disposed after a stop that ran out of time (a handler that ignores its token) disposes the scheduler while
        // it waits for the next task to fall due, and only then is the wait's token cancelled. Disposing the wake
        // semaphore under that wait left it pending forever, and the server's cluster tasks with it.
        var task = new SignaledTask(TimeSpan.FromHours(1));
        using var scheduler = await BuildAsync(task);
        using var stop = new CancellationTokenSource();
        var running = scheduler.RunAsync(stop.Token);
        (await task.Ran.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the first pass did not run the task");

        // Act
        scheduler.Dispose();
        await stop.CancelAsync();

        // Assert
        await Should.NotThrowAsync(running.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    private Task<ClusterTaskScheduler<TestContext>> BuildAsync(IServerTask task) => BuildAsync([task], TimeSpan.Zero);

    private async Task<ClusterTaskScheduler<TestContext>> BuildAsync(
        IServerTask[] tasks,
        TimeSpan signalInterval,
        TimeProvider? time = null,
        RenewalHook? renewals = null,
        CapturingLoggerProvider? logs = null,
        bool gated = false,
        string? skipsTimerSlot = null)
    {
        var services = new ServiceCollection();

        // gated: the server context as UseSqlite() builds it, behind the provider's write gate (SQLite only).
        services.AddScoped(_ => gated ? GatedSqliteContext() : _fixture.CreateContext());
        services.AddTestServerContext<TestContext>();
        var queries = TestTasks.QueriesFor(_fixture.CreateContext());
        services.AddSingleton(renewals == null ? queries : RenewalHookProxy.Wrap(queries, renewals));
        foreach (var task in tasks)
        {
            services.AddSingleton(task);
        }

        var provider = services.BuildServiceProvider();

        // Each scheduler is a live server, so two of them see each other in the claim's liveness check.
        var serverId = await AddServerAsync();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var scheduler = new ClusterTaskScheduler<TestContext>(
            tasks
                .Select(ServerTaskInfo.From)
                .Select(x => string.Equals(x.Name, skipsTimerSlot, StringComparison.Ordinal) ? x with { SkipsTimerSlot = true } : x),
            new ServerTaskRunner<TestContext>(scopes),
            scopes,
            time ?? TimeProvider.System,
            serverId,
            logs?.CreateLogger(nameof(ClusterTaskScheduler<TestContext>)) ?? NullLogger.Instance,
            signalInterval,
            TimeSpan.FromMinutes(5));
        await scheduler.RegisterAsync(Ct);

        return scheduler;
    }

    private TestContext GatedSqliteContext() =>
        new(
            new DbContextOptionsBuilder<TestContext>()
                .UseSqlite(((SqliteClassFixture)_fixture).ConnectionString)
                .AddInterceptors(Warp.Provider.Sqlite.SqliteWriteGateInterceptor.Instance)
                .Options);

    // A live server row (rule 6.23 liveness is read on the database clock; the window is five minutes).
    private async Task<Guid> AddServerAsync()
    {
        var id = Guid.NewGuid();
        await using var ctx = _fixture.CreateContext();
        ctx.Set<Server>().Add(new Server { Id = id, StartedTime = DateTime.UtcNow, LastHeartbeatTime = DateTime.UtcNow, CoordinationVersion = ServerCoordination.LeaseVersion });
        await ctx.SaveChangesAsync(Ct);

        return id;
    }

    private static async Task RunOnceAsync(ClusterTaskScheduler<TestContext> scheduler, string name)
    {
        await scheduler.PassAsync(Ct);
        if (scheduler.RunningTask(name) is { } running)
        {
            await running;
        }
    }

    // Makes the task due on its row, behind the scheduler's back, and has the scheduler forget the due
    // time it was told, as it would only after a completion.
    private async Task MakeDueAsync(ClusterTaskScheduler<TestContext> scheduler, string name)
    {
        scheduler.ForgetDueTimes();
        await using var ctx = _fixture.CreateContext();
        await ctx.Set<ClusterTask>()
            .Where(x => x.Name == name)
            .ExecuteUpdateAsync(
                x => x
                    .SetProperty(y => y.NextRunAt, DateTime.UnixEpoch)
                    .SetProperty(y => y.LeaseUntil, (DateTime?)null),
                Ct);
    }

    private async Task<ClusterTask> ReadAsync(string name)
    {
        await using var ctx = _fixture.CreateContext();

        return await ctx.Set<ClusterTask>().AsNoTracking().SingleAsync(x => x.Name == name, Ct);
    }

    private sealed class PinnedTask(TimeSpan interval) : IServerTask
    {
        public const string TaskName = "pinned";

        private int _runs;

        public BarrierSignal Barrier { get; } = new();

        public int Runs => Volatile.Read(ref _runs);

        public bool Cancelled { get; private set; }

        public string Name => TaskName;

        public string? LockKey => ClusterTaskSchedulerTestsBase.TaskLockKey;

        public TimeSpan? DefaultInterval => interval;

        public bool RerunImmediately => false;

        public async Task<string?> ExecuteAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _runs);
            Barrier.Running.Release();
            try
            {
                await Barrier.CanFinish.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }

            return null;
        }
    }

    // A timer-only task pinned in its run by a barrier shared with others, under a lock key of its own.
    private sealed class SlotTask(string name, BarrierSignal barrier) : IServerTask
    {
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public string Name => name;

        public string? LockKey => "warp:test:slot:" + name;

        public TimeSpan? DefaultInterval => TimeSpan.FromHours(1);

        public bool RerunImmediately => false;

        public async Task<string?> ExecuteAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _runs);
            barrier.Running.Release();
            await barrier.CanFinish.WaitAsync(ct);

            return null;
        }
    }

    private sealed class IdleTask(TimeSpan interval) : IServerTask
    {
        public const string TaskName = "idle";

        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public string Name => TaskName;

        public string? LockKey => ClusterTaskSchedulerTestsBase.TaskLockKey;

        public TimeSpan? DefaultInterval => interval;

        public Task<string?> ExecuteAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _runs);

            return Task.FromResult<string?>(null);
        }
    }

    private sealed class DrainingTask(TimeSpan interval, bool backlogRemains) : IServerTask, IReportsBacklog
    {
        public const string TaskName = "draining";

        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public string Name => TaskName;

        public string? LockKey => ClusterTaskSchedulerTestsBase.TaskLockKey;

        public TimeSpan? DefaultInterval => interval;

        public bool BacklogRemains => backlogRemains;

        public Task<string?> ExecuteAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _runs);

            return Task.FromResult<string?>("drained");
        }
    }

    private sealed class TimerOnlyTask(string name) : IServerTask
    {
        public SemaphoreSlim Ran { get; } = new(0);

        public string Name => name;

        public string? LockKey => "warp:test:timer:" + name;

        public TimeSpan? DefaultInterval => TimeSpan.FromHours(1);

        public bool RerunImmediately => false;

        public Task<string?> ExecuteAsync(CancellationToken ct)
        {
            Ran.Release();

            return Task.FromResult<string?>(null);
        }
    }

    private sealed class SignaledTask(TimeSpan interval) : IServerTask
    {
        public const string TaskName = "signaled";

        private int _runs;

        public SemaphoreSlim Ran { get; } = new(0);

        public int Runs => Volatile.Read(ref _runs);

        public string Name => TaskName;

        public string? LockKey => ClusterTaskSchedulerTestsBase.TaskLockKey;

        public TimeSpan? DefaultInterval => interval;

        public IEnumerable<ServerTaskSignal> Signals => [ServerTaskSignal.JobFinalized];

        public Task<string?> ExecuteAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _runs);
            Ran.Release();

            return Task.FromResult<string?>(null);
        }
    }

    // Records, per run, whether the runner said its schedule started it.
    private sealed class ScheduleAwareTask : IServerTask, IScheduledRunAware
    {
        public const string TaskName = "schedule-aware";

        private bool _scheduled;

        public ConcurrentQueue<bool> Runs { get; } = new();

        public string Name => TaskName;

        public string? LockKey => ClusterTaskSchedulerTestsBase.TaskLockKey;

        public TimeSpan? DefaultInterval => TimeSpan.FromHours(1);

        public IEnumerable<ServerTaskSignal> Signals => [ServerTaskSignal.JobFinalized];

        public void BeginRun(bool scheduled) => _scheduled = scheduled;

        public Task<string?> ExecuteAsync(CancellationToken ct)
        {
            Runs.Enqueue(_scheduled);

            return Task.FromResult<string?>(null);
        }
    }

    // A fake clock that reports every timer started on it, so a test can tell when a run begins its hold.
    private sealed class TimerWatchingTimeProvider : FakeTimeProvider
    {
        private readonly Channel<TimeSpan> _started = Channel.CreateUnbounded<TimeSpan>();
        private readonly ConcurrentQueue<TimeSpan> _timers = new();

        public TimerWatchingTimeProvider()
            : base(DateTimeOffset.UtcNow)
        {
        }

        public IEnumerable<TimeSpan> Timers => _timers;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timers.Enqueue(dueTime);
            _started.Writer.TryWrite(dueTime);

            return base.CreateTimer(callback, state, dueTime, period);
        }

        public async Task<bool> WaitForTimerAsync(Func<TimeSpan, bool> match, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                while (true)
                {
                    if (match(await _started.Reader.ReadAsync(timeout.Token)))
                    {
                        return true;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
        }
    }

    // What the renewal statement does in a test: fail its first call, or hang until the run ends and then
    // fail with an exception that is not an OperationCanceledException, as SQL Server's does.
    private sealed class RenewalHook
    {
        private int _calls;

        public bool FailFirst { get; init; }

        public bool HangUntilCancelled { get; init; }

        public int Calls => Volatile.Read(ref _calls);

        public SemaphoreSlim Started { get; } = new(0);

        public SemaphoreSlim Renewed { get; } = new(0);

        public async Task<bool> RenewAsync(Func<Task<bool>> renew, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _calls);
            Started.Release();
            if (HangUntilCancelled)
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw new InvalidOperationException("Operation cancelled by user.");
            }

            if (FailFirst && call == 1)
            {
                throw new InvalidOperationException("A transient renewal failure.");
            }

            var held = await renew();
            Renewed.Release();

            return held;
        }
    }

    // Forwards every query to the real provider's, except the lease renewal, which goes through the hook.
    // Not sealed: DispatchProxy.Create derives from it.
    private class RenewalHookProxy : DispatchProxy
    {
        private IWarpSqlQueries<TestContext> _target = null!;
        private RenewalHook _hook = null!;

        public static IWarpSqlQueries<TestContext> Wrap(IWarpSqlQueries<TestContext> target, RenewalHook hook)
        {
            var proxy = Create<IWarpSqlQueries<TestContext>, RenewalHookProxy>();
            var self = (RenewalHookProxy)(object)proxy;
            self._target = target;
            self._hook = hook;

            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (string.Equals(targetMethod.Name, nameof(IWarpSqlQueries<TestContext>.RenewClusterTaskLeaseAsync), StringComparison.Ordinal))
            {
                return _hook.RenewAsync(() => (Task<bool>)Forward(targetMethod, args)!, (CancellationToken)args![^1]!);
            }

            return Forward(targetMethod, args);
        }

        private object? Forward(MethodInfo targetMethod, object?[]? args)
        {
            try
            {
                return targetMethod.Invoke(_target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
