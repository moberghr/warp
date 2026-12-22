using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.Worker;

// A worker's writes to a job it ran (the batched completion and the keep-alive renewal) touch the row only
// while it is still that run's. StaleJobRecovery can take a job back while its handler still runs (a long
// pause, a lost keep-alive), and another claim can then take it: the old run finishing afterwards wrote
// Completed over the new run's row, and its renewals kept the new run's row alive under the old worker.
[GenerateDatabaseTests]
public abstract class JobRunOwnershipTestsBase : IAsyncLifetime
{
    private static readonly DateTime ClaimedAt = new(2026, 4, 17, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ClaimedAgainAt = ClaimedAt.AddMinutes(10);

    private readonly IDatabaseFixture _fixture;

    protected JobRunOwnershipTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteJobsAsync_JobTakenBackAndClaimedAgainWhileTheRunHeldIt_LeavesTheNewClaimsRow(bool sameGroup)
    {
        // Arrange — the same group claiming it again stamps the same id, so only the keep-alive tells the
        // two claims apart.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var run = await ClaimAsync();
        var newClaimer = sameGroup ? run.ClaimedBy : Guid.NewGuid();
        await StampAsync(run.JobId, newClaimer, ClaimedAgainAt);

        // Act
        IReadOnlyCollection<Guid> written;
        await using (var context = _fixture.CreateContext())
        {
            written = await TestTasks.QueriesFor(context).CompleteJobsAsync(context, [Finished(run.JobId)], [run], [Log(run.JobId)], ct);
        }

        // Assert
        written.ShouldBeEmpty();
        var row = await ReadAsync(run.JobId);
        row.CurrentState.ShouldBe(State.Processing);
        row.CurrentWorkerId.ShouldBe(newClaimer);
        row.LastKeepAlive.ShouldBe(ClaimedAgainAt);
        (await LogCountAsync(run.JobId)).ShouldBe(0);
    }

    [TimedFact]
    public async Task CompleteJobsAsync_RowRenewedByTheRunsWorker_WritesIt()
    {
        // Arrange — after the first renewal the row carries the worker and a later keep-alive.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var run = await ClaimAsync();
        await StampAsync(run.JobId, run.WorkerId, ClaimedAgainAt);

        // Act
        IReadOnlyCollection<Guid> written;
        await using (var context = _fixture.CreateContext())
        {
            written = await TestTasks.QueriesFor(context).CompleteJobsAsync(context, [Finished(run.JobId)], [run], [Log(run.JobId)], ct);
        }

        // Assert
        written.ShouldBe([run.JobId]);
        (await ReadAsync(run.JobId)).CurrentState.ShouldBe(State.Completed);
        (await LogCountAsync(run.JobId)).ShouldBe(1);
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenewRunningJobsAsync_JobTakenBackAndClaimedAgainWhileTheRunHeldIt_LeavesTheNewClaimsRow(bool sameGroup)
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var run = await ClaimAsync();
        var newClaimer = sameGroup ? run.ClaimedBy : Guid.NewGuid();
        await StampAsync(run.JobId, newClaimer, ClaimedAgainAt);

        // Act
        await using (var context = _fixture.CreateContext())
        {
            await TestTasks.QueriesFor(context).RenewRunningJobsAsync(context, [run], ClaimedAgainAt.AddMinutes(1), ct);
        }

        // Assert
        var row = await ReadAsync(run.JobId);
        row.CurrentWorkerId.ShouldBe(newClaimer);
        row.LastKeepAlive.ShouldBe(ClaimedAgainAt);
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenewRunningJobsAsync_RowStillTheRuns_RenewsItAndStampsTheWorker(bool renewedBefore)
    {
        // Arrange — the first renewal finds the row as the claim left it, later ones as the last renewal did.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var run = await ClaimAsync();
        if (renewedBefore)
        {
            await StampAsync(run.JobId, run.WorkerId, ClaimedAgainAt);
        }

        var now = ClaimedAgainAt.AddMinutes(1);

        // Act
        await using (var context = _fixture.CreateContext())
        {
            await TestTasks.QueriesFor(context).RenewRunningJobsAsync(context, [run], now, ct);
        }

        // Assert
        var row = await ReadAsync(run.JobId);
        row.CurrentWorkerId.ShouldBe(run.WorkerId);
        row.LastKeepAlive.ShouldBe(now);
    }

    [TimedFact]
    public async Task CompleteJobsAsync_ClaimedAgainByTheSameWorkerAndRenewed_LeavesTheNewClaimsRow()
    {
        // Arrange — #347: the new claim reached the same worker, which renewed it, so the worker id and the
        // keep-alive match the old run's renewed stamps. Only the run id tells the two runs apart.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var run = await ClaimAsync();
        await StampAsync(run.JobId, run.WorkerId, ClaimedAgainAt);
        var newRun = await NewRunAsync(run.JobId);

        // Act
        IReadOnlyCollection<Guid> written;
        await using (var context = _fixture.CreateContext())
        {
            written = await TestTasks.QueriesFor(context).CompleteJobsAsync(context, [Finished(run.JobId)], [run], [Log(run.JobId)], ct);
        }

        // Assert
        written.ShouldBeEmpty();
        var row = await ReadAsync(run.JobId);
        row.CurrentState.ShouldBe(State.Processing);
        row.RunId.ShouldBe(newRun);
        (await LogCountAsync(run.JobId)).ShouldBe(0);
    }

    [TimedFact]
    public async Task RenewRunningJobsAsync_ClaimedAgainByTheSameWorkerAndRenewed_LeavesTheNewClaimsRow()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var run = await ClaimAsync();
        await StampAsync(run.JobId, run.WorkerId, ClaimedAgainAt);
        await NewRunAsync(run.JobId);

        // Act
        IReadOnlyCollection<Guid> cancelled;
        await using (var context = _fixture.CreateContext())
        {
            cancelled = await TestTasks.QueriesFor(context).RenewRunningJobsAsync(context, [run], ClaimedAgainAt.AddMinutes(1), ct);
        }

        // Assert
        cancelled.ShouldBeEmpty();
        (await ReadAsync(run.JobId)).LastKeepAlive.ShouldBe(ClaimedAgainAt);
    }

    // Rule 8.5: the renewal says what was asked of each job it reports, which is how a worker tells a cancel
    // (the job ends Failed) from a delete (it ends Deleted) without another statement.
    [TimedTheory]
    [InlineData(CancellationMode.Graceful)]
    [InlineData(CancellationMode.GracefulFail)]
    public async Task RenewRunningJobsWithModeAsync_CancellationRequested_ReturnsTheJobWithTheRequestedMode(CancellationMode requested)
    {
        // Arrange — one job asked to stop, one left alone.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var run = await ClaimAsync();
        var untouched = await ClaimAsync();
        await RequestCancellationAsync(run.JobId, requested);
        var now = ClaimedAgainAt.AddMinutes(1);

        // Act
        IReadOnlyCollection<RunningJobCancellation> cancelled;
        await using (var context = _fixture.CreateContext())
        {
            cancelled = await TestTasks.QueriesFor(context).RenewRunningJobsWithModeAsync(context, [run, untouched], now, ct);
        }

        // Assert — and both rows are renewed all the same.
        cancelled.ShouldBe([new RunningJobCancellation(run.JobId, requested)]);
        (await ReadAsync(run.JobId)).LastKeepAlive.ShouldBe(now);
        (await ReadAsync(untouched.JobId)).LastKeepAlive.ShouldBe(now);
    }

    // The member from before the mode travelled with the id still reports both kinds of request.
    [TimedTheory]
    [InlineData(CancellationMode.Graceful)]
    [InlineData(CancellationMode.GracefulFail)]
    public async Task RenewRunningJobsAsync_CancellationRequested_ReturnsTheJob(CancellationMode requested)
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var run = await ClaimAsync();
        await RequestCancellationAsync(run.JobId, requested);

        // Act
        IReadOnlyCollection<Guid> cancelled;
        await using (var context = _fixture.CreateContext())
        {
            cancelled = await TestTasks.QueriesFor(context).RenewRunningJobsAsync(context, [run], ClaimedAgainAt.AddMinutes(1), ct);
        }

        // Assert
        cancelled.ShouldBe([run.JobId]);
    }

    // #576: the renewal names, from the same statement, the jobs whose row is no longer the run's, so the monitor
    // can stop their handlers. A cancel asked of a row still the run's is reported as before.
    [TimedFact]
    public async Task RenewRunningJobsAndReportAsync_RowsTakenOverOrFinished_NamesThemAsNotRenewed()
    {
        // Arrange — one row still the run's (asked to cancel), one claimed again by another run, one finished.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var stillOurs = await ClaimAsync();
        var takenOver = await ClaimAsync();
        var finished = await ClaimAsync();
        await RequestCancellationAsync(stillOurs.JobId, CancellationMode.GracefulFail);
        await NewRunAsync(takenOver.JobId);
        await StampAsync(takenOver.JobId, Guid.NewGuid(), ClaimedAgainAt);
        await FinishAsync(finished.JobId);
        var now = ClaimedAgainAt.AddMinutes(1);

        // Act
        RunningJobRenewal renewal;
        await using (var context = _fixture.CreateContext())
        {
            renewal = await TestTasks.QueriesFor(context).RenewRunningJobsAndReportAsync(context, [stillOurs, takenOver, finished], now, ct);
        }

        // Assert — the taken-over row keeps the new claim's stamps.
        renewal.Cancellations.ShouldBe([new RunningJobCancellation(stillOurs.JobId, CancellationMode.GracefulFail)]);
        renewal.NotRenewed.ShouldNotBeNull().ShouldBe([takenOver.JobId, finished.JobId], ignoreOrder: true);
        renewal.NotRenewedRuns.ShouldNotBeNull().ShouldBe([takenOver, finished], ignoreOrder: true);
        (await ReadAsync(stillOurs.JobId)).LastKeepAlive.ShouldBe(now);
        (await ReadAsync(takenOver.JobId)).LastKeepAlive.ShouldBe(ClaimedAgainAt);
    }

    // The same group claimed the job again after StaleJobRecovery took it back, while the earlier run's handler still
    // ran: both runs are in one renewal, under one job id. Only the run that no longer holds the row is named, and the
    // newer run is renewed (and asked to cancel, as its row says).
    [TimedFact]
    public async Task RenewRunningJobsAndReportAsync_TwoRunsOfOneJob_NamesOnlyTheRunThatNoLongerHoldsTheRow()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var older = await ClaimAsync();
        var newerRunId = await NewRunAsync(older.JobId);
        await StampAsync(older.JobId, older.WorkerId, ClaimedAgainAt);
        await RequestCancellationAsync(older.JobId, CancellationMode.Graceful);
        var newer = older with { RunId = newerRunId, ClaimedBy = older.WorkerId, ClaimedKeepAlive = ClaimedAgainAt };
        var now = ClaimedAgainAt.AddMinutes(1);

        // Act
        RunningJobRenewal renewal;
        await using (var context = _fixture.CreateContext())
        {
            renewal = await TestTasks.QueriesFor(context).RenewRunningJobsAndReportAsync(context, [older, newer], now, ct);
        }

        // Assert
        renewal.NotRenewedRuns.ShouldNotBeNull().ShouldBe([older]);

        // Job level: a job one of whose runs was renewed is not named.
        renewal.NotRenewed.ShouldNotBeNull().ShouldBeEmpty();
        renewal.Cancellations.ShouldBe([new RunningJobCancellation(older.JobId, CancellationMode.Graceful)]);
        var row = await ReadAsync(older.JobId);
        row.LastKeepAlive.ShouldBe(now);
        row.RunId.ShouldBe(newerRunId);
    }

    [TimedFact]
    public async Task RenewRunningJobsAndReportAsync_EveryRowStillTheRuns_NamesNone()
    {
        // Arrange — one renewed before (the worker's stamp), one still as the claim left it.
        var ct = Xunit.TestContext.Current.CancellationToken;
        var renewedBefore = await ClaimAsync();
        var asClaimed = await ClaimAsync();
        await StampAsync(renewedBefore.JobId, renewedBefore.WorkerId, ClaimedAgainAt);

        // Act
        RunningJobRenewal renewal;
        await using (var context = _fixture.CreateContext())
        {
            renewal = await TestTasks.QueriesFor(context).RenewRunningJobsAndReportAsync(context, [renewedBefore, asClaimed], ClaimedAgainAt.AddMinutes(1), ct);
        }

        // Assert
        renewal.Cancellations.ShouldBeEmpty();
        renewal.NotRenewed.ShouldNotBeNull().ShouldBeEmpty();
        renewal.NotRenewedRuns.ShouldNotBeNull().ShouldBeEmpty();
    }

    [TimedFact]
    public async Task ClaimEnqueuedJobsAsync_TwoClaimsOfOneJob_StampADifferentRunIdAndTheCompletionClearsIt()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = Guid.NewGuid();
        await using (var insert = _fixture.CreateContext())
        {
            insert.Set<Job>().Add(new Job
            {
                Id = jobId,
                Kind = JobKind.Job,
                CurrentState = State.Enqueued,
                Type = "test",
                Message = "{}",
                CreateTime = ClaimedAt,
                ScheduleTime = ClaimedAt,
                Queue = "default",
            });
            await insert.SaveChangesAsync(ct);
        }

        var worker = Guid.NewGuid();

        // Act — claimed, put back as StaleJobRecovery would, claimed again, then completed.
        Job first;
        await using (var context = _fixture.CreateContext())
        {
            first = (await TestTasks.QueriesFor(context).ClaimEnqueuedJobsAsync(context, ["default"], worker, ClaimedAt, 1, null, ct)).Single();
        }

        await using (var context = _fixture.CreateContext())
        {
            await context.Set<Job>()
                .Where(x => x.Id == jobId)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.CurrentState, State.Enqueued).SetProperty(p => p.RunId, (Guid?)null), ct);
        }

        Job second;
        await using (var context = _fixture.CreateContext())
        {
            second = (await TestTasks.QueriesFor(context).ClaimEnqueuedJobsAsync(context, ["default"], worker, ClaimedAt, 1, null, ct)).Single();
        }

        IReadOnlyCollection<Guid> written;
        await using (var context = _fixture.CreateContext())
        {
            written = await TestTasks.QueriesFor(context).CompleteJobsAsync(context, [Finished(jobId)], [JobRunOwner.Of(second, Guid.NewGuid())], [Log(jobId)], ct);
        }

        // Assert
        first.RunId.ShouldNotBeNull();
        second.RunId.ShouldNotBeNull();
        second.RunId.ShouldNotBe(first.RunId);
        written.ShouldBe([jobId]);
        (await ReadAsync(jobId)).RunId.ShouldBeNull();
    }

    // A job as a claim leaves it, and the run a worker records from the row the claim returned.
    private async Task<JobRunOwner> ClaimAsync()
    {
        var job = new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Processing,
            Type = "test",
            Message = "{}",
            CreateTime = ClaimedAt,
            ScheduleTime = ClaimedAt,
            Queue = "default",
            CurrentWorkerId = Guid.NewGuid(),
            LastKeepAlive = ClaimedAt,
            RunId = Guid.NewGuid(),
        };
        await using (var insert = _fixture.CreateContext())
        {
            insert.Set<Job>().Add(job);
            await insert.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        }

        return JobRunOwner.Of(await ReadAsync(job.Id), Guid.NewGuid());
    }

    private async Task StampAsync(Guid jobId, Guid? workerId, DateTime keepAlive)
    {
        await using var context = _fixture.CreateContext();
        await context.Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(
                x => x
                    .SetProperty(p => p.CurrentWorkerId, workerId)
                    .SetProperty(p => p.LastKeepAlive, keepAlive),
                Xunit.TestContext.Current.CancellationToken);
    }

    private async Task FinishAsync(Guid jobId)
    {
        await using var context = _fixture.CreateContext();
        await context.Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(
                x => x
                    .SetProperty(p => p.CurrentState, State.Completed)
                    .SetProperty(p => p.RunId, (Guid?)null),
                Xunit.TestContext.Current.CancellationToken);
    }

    private async Task RequestCancellationAsync(Guid jobId, CancellationMode mode)
    {
        await using var context = _fixture.CreateContext();
        await context.Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.CancellationMode, mode), Xunit.TestContext.Current.CancellationToken);
    }

    // Another claim of the same row: a fresh run id, the worker stamps left as they are.
    private async Task<Guid> NewRunAsync(Guid jobId)
    {
        var runId = Guid.NewGuid();
        await using var context = _fixture.CreateContext();
        await context.Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.RunId, runId), Xunit.TestContext.Current.CancellationToken);

        return runId;
    }

    private async Task<Job> ReadAsync(Guid jobId)
    {
        await using var context = _fixture.CreateContext();

        return await context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .SingleAsync(Xunit.TestContext.Current.CancellationToken);
    }

    private async Task<int> LogCountAsync(Guid jobId)
    {
        await using var context = _fixture.CreateContext();

        return await context.Set<JobLog>()
            .Where(x => x.JobId == jobId)
            .CountAsync(Xunit.TestContext.Current.CancellationToken);
    }

    private static Job Finished(Guid jobId) => new()
    {
        Id = jobId,
        CurrentState = State.Completed,
        ScheduleTime = ClaimedAt,
        ExpireAt = ClaimedAgainAt.AddDays(1),
    };

    private static JobLog Log(Guid jobId) => new()
    {
        JobId = jobId,
        EventType = "Completed",
        Timestamp = ClaimedAgainAt,
        Level = "Information",
        Message = $"Job {jobId} completed",
    };
}
