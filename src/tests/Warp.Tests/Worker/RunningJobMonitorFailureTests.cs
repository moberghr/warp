using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker;

namespace Warp.Tests.Worker;

// The group's monitor (rule 6.14) when something fails: a handler's cancellation callback that blocks, a
// log save that fails, a worker that reuses its "Processing" row holder for the next job.
[GenerateDatabaseTests]
public abstract class RunningJobMonitorFailureTestsBase : IAsyncLifetime
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);

    private readonly IDatabaseFixture _fixture;

    protected RunningJobMonitorFailureTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task Tick_ACancellationCallbackBlocks_TheGroupsOtherJobsAreStillRenewed()
    {
        // Arrange: the renewal asks to cancel job A, whose handler's cancellation callback blocks.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobA = await InsertProcessingJobAsync();
        var jobB = await InsertProcessingJobAsync();
        using var blocked = new ManualResetEventSlim();
        using var renewals = new SemaphoreSlim(0);
        var calls = 0;
        var monitor = CreateMonitor(
            (_, _, _, _) =>
            {
                renewals.Release();
                IReadOnlyCollection<RunningJobCancellation> cancel = Interlocked.Increment(ref calls) == 1 ? [new(jobA, CancellationMode.Graceful)] : [];

                return Task.FromResult(Renewal(cancel));
            },
            new RecordingLogger());
        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();
        ctsA.Token.Register(() => blocked.Wait(TimeSpan.FromSeconds(8)));
        using var entryA = Register(monitor, jobA, ctsA, new DeferredJobLog());
        using var entryB = Register(monitor, jobB, ctsB, new DeferredJobLog());

        try
        {
            // Act + Assert: the next renewal still comes while A's callback is blocked.
            (await renewals.WaitAsync(TimeSpan.FromSeconds(2), ct)).ShouldBeTrue("the first renewal never ran");
            (await renewals.WaitAsync(TimeSpan.FromSeconds(2), ct)).ShouldBeTrue("a blocked cancellation callback held the group's monitor");
        }
        finally
        {
            blocked.Set();
        }
    }

    [TimedFact]
    public async Task Tick_TheLogSaveFails_TheNextTickWritesTheRows()
    {
        // Arrange: a row with the "Processing" row's id already exists, so the save fails on the key.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var logger = new RecordingLogger();
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(ticks.Renew(NoCancellations), logger);
        var processing = new DeferredJobLog();
        var row = ProcessingRow(jobId);
        await InsertClashingLogAsync(row.Id);
        processing.Set(row);
        using var cts = new CancellationTokenSource();
        var logs = new JobLogCollector { JobId = jobId };
        logs.Add("Information", "handler line");
        using var entry = monitor.Register(Run(jobId), logs, new JobProgressCollector { JobId = jobId }, processing, cts, CancellationToken.None);
        (await logger.Warnings.WaitAsync(TimeSpan.FromSeconds(3), ct)).ShouldBeTrue("the save never failed");

        // Act: the clash goes away; the next tick saves again.
        await DeleteLogAsync(row.Id);
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert
        (await CountLogsAsync(jobId)).ShouldBe(2);
    }

    [TimedFact]
    public async Task Tick_TheLogSaveFails_TheCancellationTheRenewalReturnedIsStillApplied()
    {
        // Arrange: the tick's save fails on a clashing key.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var calls = 0;
        var monitor = CreateMonitor(
            (_, _, _, _) =>
            {
                IReadOnlyCollection<RunningJobCancellation> cancel = Interlocked.Increment(ref calls) == 1 ? [new(jobId, CancellationMode.Graceful)] : [];

                return Task.FromResult(Renewal(cancel));
            },
            new RecordingLogger());
        var processing = new DeferredJobLog();
        var row = ProcessingRow(jobId);
        await InsertClashingLogAsync(row.Id);
        processing.Set(row);
        using var cts = new CancellationTokenSource();

        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cts.Token.Register(() => cancelled.TrySetResult());

        // Act
        using var entry = monitor.Register(Run(jobId), new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, processing, cts, CancellationToken.None);

        // Assert
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        cts.IsCancellationRequested.ShouldBeTrue();
    }

    [TimedFact]
    public async Task Tick_TheHolderHoldsAnotherJobsProcessingRow_ItIsNotTaken()
    {
        // Arrange: a worker reuses one holder for every job it runs; this one already holds job B's row.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobA = await InsertProcessingJobAsync();
        var jobB = await InsertProcessingJobAsync();
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(ticks.Renew(NoCancellations), new RecordingLogger());
        var holder = new DeferredJobLog();
        holder.Set(ProcessingRow(jobB));
        using var cts = new CancellationTokenSource();
        var logs = new JobLogCollector { JobId = jobA };
        logs.Add("Information", "a line, so the tick saves");

        // Act
        using (var entry = Register(monitor, jobA, cts, holder, logs))
        {
            await ticks.WaitForTickAfterNowAsync(ct);
        }

        // Assert
        (await CountLogsAsync(jobA)).ShouldBe(1);
        (await CountLogsAsync(jobB)).ShouldBe(0);
        holder.Take().ShouldNotBeNull().JobId.ShouldBe(jobB);
    }

    // Rule 8.5: the renewal says whether a cancel or a delete was asked for, and the worker reads it from its
    // watch once it sees its token cancelled. Read here from the token's own callback: the mode is already
    // there when the cancellation is observed.
    [TimedTheory]
    [InlineData(CancellationMode.Graceful)]
    [InlineData(CancellationMode.GracefulFail)]
    public async Task Tick_TheRenewalAsksToCancelAJob_ItsWatchReportsTheRequestedModeWhenTheTokenIsCancelled(CancellationMode requested)
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var monitor = CreateMonitor(
            (_, _, _, _) => Task.FromResult(Renewal([new(jobId, requested)])),
            new RecordingLogger());
        using var cts = new CancellationTokenSource();
        var watch = new TaskCompletionSource<RunningJobMonitor.IWatchedJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new TaskCompletionSource<CancellationMode>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cts.Token.Register(() => seen.TrySetResult(watch.Task.Result.RequestedCancellation));

        // Act
        using var entry = monitor.Register(Run(jobId), new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), cts, CancellationToken.None);
        watch.SetResult(entry);

        // Assert
        (await seen.Task.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBe(requested);
        entry.RequestedCancellation.ShouldBe(requested);
    }

    [TimedFact]
    public async Task Register_NothingAskedOfTheJob_ItsWatchReportsNoCancellation()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(ticks.Renew(NoCancellations), new RecordingLogger());
        using var cts = new CancellationTokenSource();

        // Act
        using var entry = monitor.Register(Run(jobId), new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), cts, CancellationToken.None);
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert
        entry.RequestedCancellation.ShouldBe(CancellationMode.None);
        cts.IsCancellationRequested.ShouldBeFalse();
    }

    // #576: a row the renewal left alone is no longer the run's (StaleJobRecovery took the job back), so the
    // handler is stopped, its watch saying why before the token is cancelled, with no cancel or delete asked.
    [TimedFact]
    public async Task Tick_TheRenewalNamesAJobAsNotRenewed_ItsTokenIsCancelledAndItsWatchSaysTakenOver()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var monitor = CreateMonitor((_, _, _, _) => Task.FromResult(Renewal([], [jobId])), new RecordingLogger());
        using var cts = new CancellationTokenSource();
        var watch = new TaskCompletionSource<RunningJobMonitor.IWatchedJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cts.Token.Register(() => seen.TrySetResult(watch.Task.Result.TakenOver));

        // Act
        using var entry = monitor.Register(Run(jobId), new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), cts, CancellationToken.None);
        watch.SetResult(entry);

        // Assert
        (await seen.Task.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue();
        entry.RequestedCancellation.ShouldBe(CancellationMode.None);
    }

    // The same group claimed the job again (taken back by StaleJobRecovery) while the earlier run's handler still ran:
    // each run has a watch of its own, so the newer one does not replace the older. The renewal names the older run
    // (the newer holds the row): its handler is cancelled as taken over, and the newer run is renewed and flushed on.
    [TimedFact]
    public async Task Tick_TheGroupRunsAJobAgainBesideItsLostRun_OnlyTheLostRunIsCancelledAndTheNewerIsRenewed()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var older = Run(jobId) with { RunId = Guid.NewGuid() };
        var newer = Run(jobId) with { RunId = Guid.NewGuid() };
        var renewedNewer = 0;
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(
            ticks.Renew((_, runs, _, _) =>
            {
                if (runs.Contains(newer))
                {
                    Interlocked.Increment(ref renewedNewer);
                }

                return Task.FromResult(RenewalOfRuns([.. runs.Where(x => x == older)]));
            }),
            new RecordingLogger());
        using var olderCts = new CancellationTokenSource();
        using var newerCts = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = olderCts.Token.Register(() => cancelled.TrySetResult());

        // Act
        using var olderWatch = monitor.Register(older, new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), olderCts, CancellationToken.None);
        using var newerWatch = monitor.Register(newer, OneLine(jobId), new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), newerCts, CancellationToken.None);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var renewedBefore = Volatile.Read(ref renewedNewer);
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert
        olderWatch.TakenOver.ShouldBeTrue();
        newerWatch.TakenOver.ShouldBeFalse();

        // Only the run that holds the row takes the renewal's keep-alive (a finalizing write retries on it, rule 6.13).
        olderWatch.LastKeepAlive.ShouldBeNull();
        newerWatch.LastKeepAlive.ShouldNotBeNull();
        newerCts.IsCancellationRequested.ShouldBeFalse();
        Volatile.Read(ref renewedNewer).ShouldBeGreaterThan(renewedBefore);
        (await CountLogsAsync(jobId)).ShouldBe(1);
    }

    // A provider written against the job-level shape (NotRenewed only, the PR 581 contract): the row is held by the
    // newer of two runs the group watches, so the job is renewed and not named. Neither run is stopped, and both runs'
    // rows are written; the older run's writes are refused by the run id, as before per-run watches.
    [TimedFact]
    public async Task Tick_AJobLevelProviderAndTwoRunsOfOneJobTheNewerHolds_NeitherIsCancelledAndBothRowsAreWritten()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var older = Run(jobId) with { RunId = Guid.NewGuid() };
        var newer = Run(jobId) with { RunId = Guid.NewGuid() };
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(ticks.Renew((_, runs, _, _) => Task.FromResult(JobLevelRenewal(runs, holder: newer))), new RecordingLogger());
        using var olderCts = new CancellationTokenSource();
        using var newerCts = new CancellationTokenSource();

        // Act
        using var olderWatch = monitor.Register(older, OneLine(jobId), new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), olderCts, CancellationToken.None);
        using var newerWatch = monitor.Register(newer, OneLine(jobId), new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), newerCts, CancellationToken.None);
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert
        olderCts.IsCancellationRequested.ShouldBeFalse();
        newerCts.IsCancellationRequested.ShouldBeFalse();
        (await CountLogsAsync(jobId)).ShouldBe(2);
    }

    // A job-level report naming a job two watches share is no evidence against both: only the latest registration is
    // taken as lost, as when a job had one watch, and the older run's rows are still written. (Under the job-level
    // contract a named job has no run renewed, so a later renewal names the older run on its own.)
    [TimedFact]
    public async Task Tick_AJobLevelReportNamesAJobTwoRunsShare_OnlyItsLatestRegistrationIsTakenOver()
    {
        // Arrange — named once, by the first renewal that sends both runs.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var older = Run(jobId) with { RunId = Guid.NewGuid() };
        var newer = Run(jobId) with { RunId = Guid.NewGuid() };
        var named = 0;
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(
            ticks.Renew((_, runs, _, _) => Task.FromResult(
                runs.Count(x => x.JobId == jobId) == 2 && Interlocked.Exchange(ref named, 1) == 0 ? Renewal([], [jobId]) : Renewal([]))),
            new RecordingLogger());
        using var olderCts = new CancellationTokenSource();
        using var newerCts = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = newerCts.Token.Register(() => cancelled.TrySetResult());

        // Act
        using var olderWatch = monitor.Register(older, OneLine(jobId), new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), olderCts, CancellationToken.None);
        using var newerWatch = monitor.Register(newer, new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), newerCts, CancellationToken.None);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert
        newerWatch.TakenOver.ShouldBeTrue();
        olderWatch.TakenOver.ShouldBeFalse();
        olderCts.IsCancellationRequested.ShouldBeFalse();
        (await CountLogsAsync(jobId)).ShouldBe(1);
    }

    // A job-level report naming a job two watches share says no run of it was renewed: the older watch, not taken as
    // lost, must not take the renewal's keep-alive either (a finalizing write's retry bound rests on it, rule 6.13).
    [TimedFact]
    public async Task Tick_AJobLevelReportNamesAJobTwoRunsShare_NeitherWatchTakesTheRenewalsKeepAlive()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var older = Run(jobId) with { RunId = Guid.NewGuid() };
        var newer = Run(jobId) with { RunId = Guid.NewGuid() };
        var monitor = CreateMonitor((_, _, _, _) => Task.FromResult(Renewal([], [jobId])), new RecordingLogger());
        using var olderCts = new CancellationTokenSource();
        using var newerCts = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = newerCts.Token.Register(() => cancelled.TrySetResult());

        // Act — the watch is stamped before the cancel is started, so once the newer run is cancelled the tick has
        // decided both.
        using var olderWatch = monitor.Register(older, new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), olderCts, CancellationToken.None);
        using var newerWatch = monitor.Register(newer, new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), newerCts, CancellationToken.None);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        olderWatch.LastKeepAlive.ShouldBeNull();
        newerWatch.LastKeepAlive.ShouldBeNull();
    }

    // Rows a failed save left with the monitor for a retry belong to a run the next renewal finds taken over: they are
    // dropped, never written by the retry, while the group's other job's rows are. The save keeps refusing the lost run's
    // rows until that renewal, then would take them, so only the discard keeps them out.
    [TimedFact]
    public async Task Tick_ARunWhoseRowsWaitForARetryIsFoundTakenOver_TheyAreDroppedAndTheOtherJobsAreWritten()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var lostId = await InsertProcessingJobAsync();
        var otherId = await InsertProcessingJobAsync();
        var lostRun = Run(lostId);
        var refused = 0;
        var lostReported = 0;
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(
            ticks.Renew((_, runs, _, _) =>
            {
                // Once a save has refused the lost run's rows, the next renewal names that run; the refusal ends with it.
                if (Volatile.Read(ref refused) == 1 && runs.Contains(lostRun))
                {
                    Volatile.Write(ref lostReported, 1);

                    return Task.FromResult(RenewalOfRuns([lostRun]));
                }

                return Task.FromResult(Renewal([]));
            }),
            new RecordingLogger(),
            onContext: context => context.SavingChanges += (_, _) =>
            {
                if (Volatile.Read(ref lostReported) == 0 && context.ChangeTracker.Entries<JobLog>().Any(x => x.Entity.JobId == lostId))
                {
                    Volatile.Write(ref refused, 1);
                    RefuseRowsOf(context, lostId);
                }
            });
        var progress = new JobProgressCollector { JobId = lostId };
        progress.Report("step", 40);
        using var lostCts = new CancellationTokenSource();
        using var otherCts = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lostCts.Token.Register(() => cancelled.TrySetResult());

        // Act
        using var lost = monitor.Register(lostRun, OneLine(lostId), progress, new DeferredJobLog(), lostCts, CancellationToken.None);
        using var other = Register(monitor, otherId, otherCts, new DeferredJobLog(), OneLine(otherId));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert
        Volatile.Read(ref refused).ShouldBe(1);
        (await CountLogsAsync(lostId)).ShouldBe(0);
        (await CountLogsAsync(otherId)).ShouldBe(1);
    }

    // A cancel asked of a job two runs share goes to the run that holds the row: the renewed one when the provider names
    // runs (the other is lost), else the latest registration, as when a job had one watch. Never the stale run.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tick_ACancelIsAskedOfAJobTwoRunsShare_OnlyTheNewerRunIsCancelledWithTheMode(bool runLevel)
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var older = Run(jobId) with { RunId = Guid.NewGuid() };
        var newer = Run(jobId) with { RunId = Guid.NewGuid() };
        RunningJobCancellation[] cancel = [new(jobId, CancellationMode.GracefulFail)];
        using var ticks = new TickCounter();

        // As the statement does: the row, with its mode, comes back only for the run that holds it.
        var monitor = CreateMonitor(
            ticks.Renew((_, runs, _, _) =>
            {
                var cancellations = runs.Contains(newer) ? cancel : [];

                return Task.FromResult(
                    runLevel
                        ? RenewalOfRuns([.. runs.Where(x => x == older)], cancellations)
                        : new RunningJobRenewal(cancellations, null));
            }),
            new RecordingLogger());
        using var olderCts = new CancellationTokenSource();
        using var newerCts = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = newerCts.Token.Register(() => cancelled.TrySetResult());

        // Another job keeps the loop running once both runs have left it.
        var otherId = await InsertProcessingJobAsync();
        using var otherCts = new CancellationTokenSource();
        using var other = Register(monitor, otherId, otherCts, new DeferredJobLog());

        // Act
        using var olderWatch = monitor.Register(older, new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), olderCts, CancellationToken.None);
        using var newerWatch = monitor.Register(newer, new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), newerCts, CancellationToken.None);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert — the stale run is stopped only as taken over (run-level), never with the cancel's mode.
        newerWatch.RequestedCancellation.ShouldBe(CancellationMode.GracefulFail);
        olderWatch.RequestedCancellation.ShouldBe(CancellationMode.None);
        olderWatch.TakenOver.ShouldBe(runLevel);
        olderCts.IsCancellationRequested.ShouldBe(runLevel);
    }

    // A provider may name a lost run by its ids alone (worker and claim stamp not echoed back): only JobId and RunId of a
    // reported run are read, so it is still found taken over, its rows are dropped and it takes no keep-alive. The
    // group's other job is renewed and its rows written.
    [TimedFact]
    public async Task Tick_AProviderNamesALostRunByItsIdsAlone_ItIsTakenOverAndItsRowsAreDropped()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var lostId = await InsertProcessingJobAsync();
        var otherId = await InsertProcessingJobAsync();
        var lostRun = Run(lostId) with { RunId = Guid.NewGuid() };
        RunningJobRenewal Report(IReadOnlyList<JobRunOwner> runs) => runs.Contains(lostRun)
            ? RenewalOfRuns([new JobRunOwner(lostRun.JobId, Guid.Empty, null, null, lostRun.RunId)])
            : RenewalOfRuns([]);
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(ticks.Renew((_, runs, _, _) => Task.FromResult(Report(runs))), new RecordingLogger());
        using var lostCts = new CancellationTokenSource();
        using var otherCts = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lostCts.Token.Register(() => cancelled.TrySetResult());

        // Act
        using var lost = monitor.Register(lostRun, OneLine(lostId), new JobProgressCollector { JobId = lostId }, new DeferredJobLog(), lostCts, CancellationToken.None);
        using var other = Register(monitor, otherId, otherCts, new DeferredJobLog(), OneLine(otherId));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert
        lost.TakenOver.ShouldBeTrue();
        lost.LastKeepAlive.ShouldBeNull();
        (await CountLogsAsync(lostId)).ShouldBe(0);
        (await CountLogsAsync(otherId)).ShouldBe(1);
    }

    // A claim that stamps no run id (an outside provider) gives two runs of one job the same key, (JobId, null): the
    // monitor then holds one watch per job, as main did by job id. The later registration replaces the earlier, and
    // the earlier one's dispose leaves it watched.
    [TimedFact]
    public async Task Tick_TwoRegistrationsOfAJobWithNoRunId_TheLaterReplacesTheEarlierAsWithOneWatchPerJob()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var older = Run(jobId);
        var newer = Run(jobId);
        var sent = new System.Collections.Concurrent.ConcurrentQueue<JobRunOwner[]>();
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(
            ticks.Renew((_, runs, _, _) =>
            {
                sent.Enqueue([.. runs.Where(x => x.JobId == jobId)]);

                return Task.FromResult(Renewal([]));
            }),
            new RecordingLogger());
        using var olderCts = new CancellationTokenSource();
        using var newerCts = new CancellationTokenSource();

        // Act
        var olderWatch = monitor.Register(older, new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), olderCts, CancellationToken.None);
        using var newerWatch = monitor.Register(newer, new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), newerCts, CancellationToken.None);
        olderWatch.Dispose();
        sent.Clear();
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert — every renewal since carries the later run alone, and nothing is cancelled.
        sent.ShouldNotBeEmpty();
        sent.ShouldAllBe(x => x.Length == 1 && x[0] == newer);
        olderCts.IsCancellationRequested.ShouldBeFalse();
        newerCts.IsCancellationRequested.ShouldBeFalse();
    }

    // Which of two runs of one job registered LATER is decided by the order of registration, never by a clock reading:
    // a frozen (or coarse) clock gives both the same one. From a job-level report, the later registration is the lost one.
    [TimedFact]
    public async Task Tick_TwoRunsOfOneJobRegisteredAtOneClockReading_AJobLevelReportTakesTheLaterRegistration()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var older = Run(jobId) with { RunId = Guid.NewGuid() };
        var newer = Run(jobId) with { RunId = Guid.NewGuid() };
        var monitor = CreateMonitor((_, _, _, _) => Task.FromResult(Renewal([], [jobId])), new RecordingLogger(), clock: new FrozenClock());
        using var olderCts = new CancellationTokenSource();
        using var newerCts = new CancellationTokenSource();
        var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var olderCancelled = olderCts.Token.Register(() => decided.TrySetResult());
        await using var newerCancelled = newerCts.Token.Register(() => decided.TrySetResult());

        // Act
        using var olderWatch = monitor.Register(older, new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), olderCts, CancellationToken.None);
        using var newerWatch = monitor.Register(newer, new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), newerCts, CancellationToken.None);
        await decided.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        newerWatch.TakenOver.ShouldBeTrue();
        olderWatch.TakenOver.ShouldBeFalse();
        olderCts.IsCancellationRequested.ShouldBeFalse();
    }

    // As above, for a cancel the renewal asks of the job without naming runs: it goes to the later registration.
    [TimedFact]
    public async Task Tick_TwoRunsOfOneJobRegisteredAtOneClockReading_AJobLevelCancelGoesToTheLaterRegistration()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var older = Run(jobId) with { RunId = Guid.NewGuid() };
        var newer = Run(jobId) with { RunId = Guid.NewGuid() };
        RunningJobCancellation[] cancel = [new(jobId, CancellationMode.GracefulFail)];
        var monitor = CreateMonitor((_, _, _, _) => Task.FromResult(new RunningJobRenewal(cancel, null)), new RecordingLogger(), clock: new FrozenClock());
        using var olderCts = new CancellationTokenSource();
        using var newerCts = new CancellationTokenSource();
        var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var olderCancelled = olderCts.Token.Register(() => decided.TrySetResult());
        await using var newerCancelled = newerCts.Token.Register(() => decided.TrySetResult());

        // Act
        using var olderWatch = monitor.Register(older, new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), olderCts, CancellationToken.None);
        using var newerWatch = monitor.Register(newer, new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), newerCts, CancellationToken.None);
        await decided.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        newerWatch.RequestedCancellation.ShouldBe(CancellationMode.GracefulFail);
        olderWatch.RequestedCancellation.ShouldBe(CancellationMode.None);
        olderCts.IsCancellationRequested.ShouldBeFalse();
    }

    // The rows a tick took from a run its renewal then finds taken over belong to a job that is another run's now:
    // they are not written. The group's other job's rows, taken by the same tick, are.
    [TimedFact]
    public async Task Tick_ARunIsFoundTakenOver_TheRowsTakenFromItAreNotWritten()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var lostId = await InsertProcessingJobAsync();
        var otherId = await InsertProcessingJobAsync();
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(
            ticks.Renew((_, runs, _, _) => Task.FromResult(RenewalOfRuns([.. runs.Where(x => x.JobId == lostId)]))),
            new RecordingLogger());
        using var lostCts = new CancellationTokenSource();
        using var otherCts = new CancellationTokenSource();
        var lostHolder = new DeferredJobLog();
        lostHolder.Set(ProcessingRow(lostId));

        // Act
        using var lost = Register(monitor, lostId, lostCts, lostHolder, OneLine(lostId));
        using var other = Register(monitor, otherId, otherCts, new DeferredJobLog(), OneLine(otherId));
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert
        lostCts.IsCancellationRequested.ShouldBeTrue();
        otherCts.IsCancellationRequested.ShouldBeFalse();
        (await CountLogsAsync(lostId)).ShouldBe(0);
        (await CountLogsAsync(otherId)).ShouldBe(1);
    }

    // A provider that cannot tell which rows it left alone (NotRenewed null) stops no handler, as before #576.
    [TimedFact]
    public async Task Tick_TheProviderCannotTellWhichRowsItLeftAlone_NoHandlerIsCancelled()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(ticks.Renew((_, _, _, _) => Task.FromResult(new RunningJobRenewal([], null))), new RecordingLogger());
        using var cts = new CancellationTokenSource();

        // Act
        using var entry = Register(monitor, jobId, cts, new DeferredJobLog());
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert
        cts.IsCancellationRequested.ShouldBeFalse();
    }

    // A renewal that failed reports nothing: a job it was sent for is never read as not renewed.
    [TimedFact]
    public async Task Tick_TheRenewalFails_NoHandlerIsCancelled()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(
            ticks.Renew((_, _, _, _) => throw new TimeoutException("Injected failure: the renewal timed out")),
            new RecordingLogger());
        using var cts = new CancellationTokenSource();

        // Act
        using var entry = Register(monitor, jobId, cts, new DeferredJobLog());
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert
        cts.IsCancellationRequested.ShouldBeFalse();
    }

    // In single-worker mode a job whose worker let go while the renewal was in flight has already written its
    // ending, so the renewal finds its row finished and names it: its token must not be cancelled.
    [TimedFact]
    public async Task Tick_TheJobLetGoWhileItsRenewalWasInFlight_ItIsNotCancelledAndItsRowsAreWritten()
    {
        // Arrange: job B keeps the loop running; the first renewal lets go of A, then names it not renewed. As in
        // single-worker mode, whose finalized row comes back not renewed: A's line, taken by that tick, is still the
        // monitor's to write (rule 6.14).
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobA = await InsertProcessingJobAsync();
        var jobB = await InsertProcessingJobAsync();
        var registeredA = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var ticks = new TickCounter();
        var monitor = CreateMonitor(
            ticks.Renew(async (_, runs, _, _) =>
            {
                // The first renewal sent for A: only then is A one of the entries the tick reads the result for.
                if (!runs.Any(x => x.JobId == jobA) || Interlocked.Increment(ref calls) > 1)
                {
                    return Renewal([]);
                }

                (await registeredA.Task).Dispose();

                return Renewal([], [jobA]);
            }),
            new RecordingLogger());
        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();
        using var entryB = Register(monitor, jobB, ctsB, new DeferredJobLog());

        // Act
        registeredA.SetResult(Register(monitor, jobA, ctsA, new DeferredJobLog(), OneLine(jobA)));
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert
        ctsA.IsCancellationRequested.ShouldBeFalse();
        ctsB.IsCancellationRequested.ShouldBeFalse();
        (await CountLogsAsync(jobA)).ShouldBe(1);
    }

    // A tick takes a job's rows before it writes them, so from then on the job's completion does not carry
    // them: a host that stopped without waiting for the tick lost them with the process.
    // A taken-over handler is stopped before the tick's save, so a slow save does not keep it running: the save here
    // is held open (another job's rows) until the test has seen the cancel.
    [TimedFact]
    public async Task Tick_TheLogSaveIsSlow_ATakenOverHandlerIsCancelledBeforeItEnds()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var lostId = await InsertProcessingJobAsync();
        var otherId = await InsertProcessingJobAsync();
        using var saving = new SemaphoreSlim(0);
        using var hold = new ManualResetEventSlim();
        var monitor = CreateMonitor(
            (_, runs, _, _) => Task.FromResult(Renewal([], [.. runs.Select(x => x.JobId).Where(x => x == lostId)])),
            new RecordingLogger(),
            onContext: context => context.SavingChanges += (_, _) =>
            {
                saving.Release();
                hold.Wait(TimeSpan.FromSeconds(5));
            });
        using var lostCts = new CancellationTokenSource();
        using var otherCts = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lostCts.Token.Register(() => cancelled.TrySetResult());
        try
        {
            // Act
            using var lost = Register(monitor, lostId, lostCts, new DeferredJobLog());
            using var other = Register(monitor, otherId, otherCts, new DeferredJobLog(), OneLine(otherId));
            (await saving.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the tick never saved");

            // Assert: while the save is still held.
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            hold.IsSet.ShouldBeFalse();
        }
        finally
        {
            hold.Set();
        }
    }

    [TimedFact]
    public async Task StopAsync_ATickHoldsTheRowsOfAFinishedJob_WaitsUntilTheyAreWritten()
    {
        // Arrange: the tick has taken the job's rows and is held in its renewal, before the save.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = CreateMonitor(
            async (_, _, _, _) =>
            {
                held.TrySetResult();
                await release.Task;

                return Renewal([]);
            },
            new RecordingLogger());
        using var cts = new CancellationTokenSource();
        var entry = Register(monitor, jobId, cts, new DeferredJobLog(), OneLine(jobId));
        await held.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        entry.Dispose();

        // Act
        var stop = monitor.StopAsync();
        var stoppedWhileHeld = stop.IsCompleted;
        release.SetResult();
        await stop;

        // Assert
        stoppedWhileHeld.ShouldBeFalse("the stop did not wait for the tick in flight");
        (await CountLogsAsync(jobId)).ShouldBe(1);
    }

    [TimedFact]
    public async Task Tick_TheSaveFailsAfterTheJobFinished_ALaterTickWritesTheRows()
    {
        // Arrange: between the tick taking the rows and saving them, the job finishes and the tick's context
        // breaks. Nothing is registered any more, so only the monitor itself can still write them.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var registered = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new RecordingLogger();
        var monitor = CreateMonitor(
            async (context, _, _, _) =>
            {
                (await registered.Task).Dispose();
                await context.DisposeAsync();

                return Renewal([]);
            },
            logger);
        using var cts = new CancellationTokenSource();

        // Act
        registered.SetResult(Register(monitor, jobId, cts, new DeferredJobLog(), OneLine(jobId)));

        // Assert
        (await logger.Warnings.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the save never failed");
        await WarpTestServer.WaitUntil("The finished job's log row", async () => await CountLogsAsync(jobId) == 1, TimeSpan.FromSeconds(5), ct);
    }

    [TimedFact]
    public async Task Tick_TheScopeCannotBeCreated_TheNextTickWritesTheRows()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var logger = new RecordingLogger();
        var monitor = CreateMonitor(NoCancellations, logger, x => new FailFirstScopeFactory(x));
        using var cts = new CancellationTokenSource();

        using var entry = Register(monitor, jobId, cts, new DeferredJobLog(), OneLine(jobId));

        (await logger.Warnings.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the scope never failed");
        await WarpTestServer.WaitUntil("The job's log row", async () => await CountLogsAsync(jobId) == 1, TimeSpan.FromSeconds(5), ct);
    }

    [TimedFact]
    public async Task Tick_AFinishedJobsRowsCanNeverBeWritten_TheyAreGivenUpAndOtherJobsStillWrite()
    {
        // Arrange: the database refuses every save with a row of job A, and A finishes while its tick runs.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobA = await InsertProcessingJobAsync();
        var jobB = await InsertProcessingJobAsync();
        var registered = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new RecordingLogger();
        var monitor = CreateMonitor(
            async (_, _, _, _) =>
            {
                (await registered.Task).Dispose();

                return Renewal([]);
            },
            logger,
            onContext: x => x.SavingChanges += (_, _) => RefuseRowsOf(x, jobA));
        using var cts = new CancellationTokenSource();
        registered.SetResult(Register(monitor, jobA, cts, new DeferredJobLog(), OneLine(jobA)));
        (await logger.Warnings.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the save never failed");

        // Act + Assert: another job's rows do not wait for A's, and A's are given up with a second warning.
        using var entryB = Register(monitor, jobB, cts, new DeferredJobLog(), OneLine(jobB));
        await WarpTestServer.WaitUntil("Job B's log row", async () => await CountLogsAsync(jobB) == 1, TimeSpan.FromSeconds(5), ct);
        (await logger.Warnings.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the rows were never given up");
        (await CountLogsAsync(jobA)).ShouldBe(0);
    }

    // The connection can drop after the commit and before its acknowledgement: the rows are in the database and
    // the save throws. Saved again as they were, they failed on their key on every later tick, and with them the
    // logs of every other job of the group.
    [TimedFact]
    public async Task Tick_TheLogSaveCommitsAndThenThrows_LaterRowsOfTheGroupAreWrittenAndNoneTwice()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobA = await InsertProcessingJobAsync();
        var jobB = await InsertProcessingJobAsync();
        var logger = new RecordingLogger();
        using var ticks = new TickCounter();
        var throws = 1;
        var monitor = CreateMonitor(
            ticks.Renew(NoCancellations),
            logger,
            onContext: x => x.SavedChanges += (_, _) =>
            {
                if (Interlocked.Exchange(ref throws, 0) == 1)
                {
                    throw new TimeoutException("Injected failure: the save committed, its acknowledgement was lost");
                }
            });
        using var cts = new CancellationTokenSource();
        var processing = new DeferredJobLog();
        processing.Set(ProcessingRow(jobA));
        var logsA = OneLine(jobA);
        var progressA = new JobProgressCollector { JobId = jobA };
        progressA.Report("bar", 10);
        using var entryA = monitor.Register(Run(jobA), logsA, progressA, processing, cts, CancellationToken.None);
        (await logger.Warnings.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the save never failed");

        // Act
        logsA.Add("Information", "a later line");
        using var entryB = Register(monitor, jobB, cts, new DeferredJobLog(), OneLine(jobB));
        await ticks.WaitForTickAfterNowAsync(ct);

        // Assert: the "Processing" row, two lines and one progress row of A; and nothing failed again.
        (await CountLogsAsync(jobA)).ShouldBe(4);
        (await CountLogsAsync(jobB)).ShouldBe(1);
        logger.Warnings.CurrentCount.ShouldBe(0);
    }

    private static void RefuseRowsOf(DbContext context, Guid jobId)
    {
        if (context.ChangeTracker.Entries<JobLog>().Any(x => x.Entity.JobId == jobId))
        {
            throw new InvalidOperationException("Injected failure: the database refuses this job's rows");
        }
    }

    private static JobLogCollector OneLine(Guid jobId)
    {
        var logs = new JobLogCollector { JobId = jobId };
        logs.Add("Information", "handler line");

        return logs;
    }

    [TimedFact]
    public async Task Tick_ARenewalGoesThrough_TheWatchKnowsTheNewKeepAlive()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var claimed = DateTime.UtcNow.AddMinutes(-1);
        var renewedAt = new List<DateTime>();
        using var renewals = new SemaphoreSlim(0);
        var monitor = CreateMonitor(
            (_, _, now, _) =>
            {
                lock (renewedAt)
                {
                    renewedAt.Add(now);
                }

                renewals.Release();

                return Task.FromResult(Renewal([]));
            },
            new RecordingLogger());
        using var cts = new CancellationTokenSource();

        // Act
        using var entry = monitor.Register(new JobRunOwner(jobId, Guid.NewGuid(), null, claimed), new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), cts, CancellationToken.None);

        // Assert: by the second renewal, the first one's keep-alive is on the watch.
        (await renewals.WaitAsync(TimeSpan.FromSeconds(3), ct)).ShouldBeTrue("the first renewal never ran");
        (await renewals.WaitAsync(TimeSpan.FromSeconds(3), ct)).ShouldBeTrue("the second renewal never ran");
        DateTime first;
        lock (renewedAt)
        {
            first = renewedAt[0];
        }

        entry.LastKeepAlive.ShouldNotBeNull();
        entry.LastKeepAlive.Value.ShouldBeGreaterThanOrEqualTo(first);
    }

    [TimedFact]
    public async Task Tick_TheDatabaseClockIsCorrectedBackBetweenTwoRenewals_TheWatchKeepsTheLaterRenewal()
    {
        // Arrange: the first renewal writes T; the database clock is then corrected back by an hour, and every later
        // renewal writes T - 1 h, which is what the row then holds. The watch must say so, not keep the larger T: a
        // retry bound from T would outlast the row's lease by an hour.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var clock = new SettableClock(DateTimeOffset.UtcNow);
        var corrected = clock.GetUtcNow().UtcDateTime.AddHours(-1);
        var renewalsSeen = 0;
        using var renewals = new SemaphoreSlim(0);
        var monitor = CreateMonitor(
            (_, _, _, _) =>
            {
                if (Interlocked.Increment(ref renewalsSeen) == 1)
                {
                    clock.Set(corrected);
                }

                renewals.Release();

                return Task.FromResult(Renewal([]));
            },
            new RecordingLogger(),
            clock: clock);
        using var cts = new CancellationTokenSource();

        // Act
        using var entry = monitor.Register(new JobRunOwner(jobId, Guid.NewGuid(), null, DateTime.UtcNow.AddMinutes(-1)), new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), cts, CancellationToken.None);

        // Assert: once the third renewal has started, the second one's (corrected) keep-alive is on the watch.
        for (var i = 1; i <= 3; i++)
        {
            (await renewals.WaitAsync(TimeSpan.FromSeconds(3), ct)).ShouldBeTrue($"renewal {i} never ran");
        }

        entry.LastKeepAlive.ShouldBe(corrected);
    }

    [TimedFact]
    public async Task Tick_TheRenewalFails_TheWatchKeepsTheClaimsKeepAlive()
    {
        // Arrange: every renewal throws, so the row keeps the claim's keep-alive.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = await InsertProcessingJobAsync();
        var claimed = DateTime.UtcNow.AddMinutes(-1);
        using var renewals = new SemaphoreSlim(0);
        var monitor = CreateMonitor(
            (_, _, _, _) =>
            {
                renewals.Release();

                throw new InjectedTransientDbException("Injected: the renewal could not reach the database");
            },
            new RecordingLogger());
        using var cts = new CancellationTokenSource();

        // Act
        using var entry = monitor.Register(new JobRunOwner(jobId, Guid.NewGuid(), null, claimed), new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, new DeferredJobLog(), cts, CancellationToken.None);

        // Assert: the first renewal has ended once the second starts.
        (await renewals.WaitAsync(TimeSpan.FromSeconds(3), ct)).ShouldBeTrue("the first renewal never ran");
        (await renewals.WaitAsync(TimeSpan.FromSeconds(3), ct)).ShouldBeTrue("the second renewal never ran");
        entry.LastKeepAlive.ShouldBe(claimed);
    }

    private static Task<RunningJobRenewal> NoCancellations(DbContext context, IReadOnlyList<JobRunOwner> runs, DateTime now, CancellationToken ct) =>
        Task.FromResult(Renewal([]));

    private static RunningJobRenewal Renewal(IReadOnlyCollection<RunningJobCancellation> cancellations, IReadOnlyCollection<Guid>? notRenewed = null) =>
        new(cancellations, notRenewed ?? []);

    // As the three providers report it: by run, so of two runs of one job only the one named.
    private static RunningJobRenewal RenewalOfRuns(IReadOnlyCollection<JobRunOwner> notRenewed, IReadOnlyCollection<RunningJobCancellation>? cancellations = null) =>
        new(cancellations ?? [], [.. notRenewed.Select(x => x.JobId)]) { NotRenewedRuns = notRenewed };

    // As a provider of the job-level shape reports it (NotRenewed only): the row is held by one run, and a job is named
    // only when none of its runs was renewed.
    private static RunningJobRenewal JobLevelRenewal(IReadOnlyList<JobRunOwner> runs, JobRunOwner holder)
    {
        var renewed = runs.Where(x => x.JobId != holder.JobId || x == holder).Select(x => x.JobId).ToHashSet();

        return new([], [.. runs.Where(x => !renewed.Contains(x.JobId)).Select(x => x.JobId)]);
    }

    private static JobLog ProcessingRow(Guid jobId) => new()
    {
        JobId = jobId,
        EventType = "Processing",
        Timestamp = DateTime.UtcNow,
        Level = "Information",
        Message = $"The job {jobId} is being processed",
    };

    private static JobRunOwner Run(Guid jobId) => new(jobId, Guid.NewGuid(), null, null);

    private static IDisposable Register(RunningJobMonitor monitor, Guid jobId, CancellationTokenSource cts, DeferredJobLog holder, JobLogCollector? logs = null) =>
        monitor.Register(Run(jobId), logs ?? new JobLogCollector { JobId = jobId }, new JobProgressCollector { JobId = jobId }, holder, cts, CancellationToken.None);

    private RunningJobMonitor CreateMonitor(
        RunningJobMonitor.RenewRunningJobs renew,
        ILogger logger,
        Func<IServiceScopeFactory, IServiceScopeFactory>? wrapScopes = null,
        Action<TestContext>? onContext = null,
        TimeProvider? clock = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<TestContext>(_ =>
        {
            var context = _fixture.CreateContext();
            onContext?.Invoke(context);

            return context;
        });
        services.AddTestServerContext<TestContext>();
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var configuration = new WarpServerConfiguration { LogFlushInterval = Tick, CancellationCheckInterval = Tick };

        return new RunningJobMonitor(wrapScopes?.Invoke(scopes) ?? scopes, clock ?? TimeProvider.System, configuration, renew, logger);
    }

    private async Task<Guid> InsertProcessingJobAsync(Guid? id = null)
    {
        await using var context = _fixture.CreateContext();
        var job = new Job
        {
            Id = id ?? Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Processing,
            Type = "test",
            Message = "{}",
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            LastKeepAlive = DateTime.UtcNow,
        };
        context.Set<Job>().Add(job);
        await context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        return job.Id;
    }

    // A row of another job holding the given id, so a save of a row with that id fails.
    private async Task InsertClashingLogAsync(Guid id)
    {
        await using var context = _fixture.CreateContext();
        context.Set<JobLog>().Add(new JobLog { Id = id, JobId = Guid.NewGuid(), EventType = "Clash", Timestamp = DateTime.UtcNow, Level = "Information", Message = "clash" });
        await context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
    }

    private async Task DeleteLogAsync(Guid id)
    {
        await using var context = _fixture.CreateContext();
        await context.Set<JobLog>().Where(x => x.Id == id).ExecuteDeleteAsync(Xunit.TestContext.Current.CancellationToken);
    }

    private async Task<int> CountLogsAsync(Guid jobId)
    {
        await using var context = _fixture.CreateContext();

        return await context.Set<JobLog>().CountAsync(x => x.JobId == jobId, Xunit.TestContext.Current.CancellationToken);
    }

    // Counts the monitor's renewals, its first step on every tick, so a test can wait for a whole tick to
    // have run after a point without polling: ticks run one after another, so the second renewal to START
    // after that point follows a tick that began after it and has finished (its log save included).
    private sealed class TickCounter : IDisposable
    {
        private readonly SemaphoreSlim _renewed = new(0);
        private int _calls;

        public RunningJobMonitor.RenewRunningJobs Renew(RunningJobMonitor.RenewRunningJobs inner) =>
            (context, runs, now, ct) =>
            {
                Interlocked.Increment(ref _calls);
                _renewed.Release();

                return inner(context, runs, now, ct);
            };

        public async Task WaitForTickAfterNowAsync(CancellationToken ct)
        {
            var target = Volatile.Read(ref _calls) + 2;
            while (Volatile.Read(ref _calls) < target)
            {
                (await _renewed.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the monitor stopped ticking");
            }
        }

        public void Dispose() => _renewed.Dispose();
    }

    private sealed class FailFirstScopeFactory : IServiceScopeFactory
    {
        private readonly IServiceScopeFactory _inner;
        private int _calls;

        public FailFirstScopeFactory(IServiceScopeFactory inner) => _inner = inner;

        public IServiceScope CreateScope() =>
            Interlocked.Increment(ref _calls) == 1
                ? throw new InvalidOperationException("Injected failure: no scope")
                : _inner.CreateScope();
    }

    private sealed class RecordingLogger : ILogger
    {
        public SemaphoreSlim Warnings { get; } = new(0);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Release();
            }
        }
    }

    // Every reading, wall time and timestamp, is the same one.
    private sealed class FrozenClock : TimeProvider
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => 0;
    }

    private sealed class SettableClock(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;

        public void Set(DateTime now) => Interlocked.Exchange(ref _ticks, now.Ticks);

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
    }
}
