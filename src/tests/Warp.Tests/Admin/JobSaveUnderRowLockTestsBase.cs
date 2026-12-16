using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.Admin;

/// <summary>
/// Rule 2.14: the dashboard's services run on Warp's own context, whose model makes <c>Job.RunId</c> a concurrency
/// token (#347), so a tracked job they save carries the run-id predicate. That is safe only while every such save
/// writes a row its own transaction row-locked before reading it (the run id cannot move in between, and the update
/// locks the same row in the same order with or without the predicate). These run each job command that writes a
/// tracked job through an <c>AddWarp</c>-only host's real context with <see cref="JobSaveLockGuard"/>, which records
/// any tracked job save that is not of the instance the saving transaction locked. A new site that saves a tracked
/// job read without the lock fails here; give it the lock (<c>LockJobByIdWaitAsync</c>) or write it with
/// <c>ExecuteUpdateAsync</c>, which never carries a concurrency predicate.
/// </summary>
[GenerateDatabaseTests]
public abstract class JobSaveUnderRowLockTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;
    private readonly JobSaveLockGuard _guard = new();

    protected JobSaveUnderRowLockTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task DeleteJob_CompletedJob_SavesItUnderItsRowLock()
    {
        var jobId = await SeedAsync(Job(State.Completed));
        await using var host = BuildHost();
        await using var scope = host.Services.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IJobCommandService>().DeleteJob(jobId);

        (await ReadAsync(jobId)).CurrentState.ShouldBe(State.Deleted);
        _guard.GuardedSaves.ShouldBe(1);
        _guard.Violations.ShouldBeEmpty();
    }

    // A running job carries its run's id: the cancellation request's update is guarded on it and must still land.
    [TimedFact]
    public async Task DeleteJob_ProcessingJobWithARunId_RequestsCancellationUnderItsRowLock()
    {
        var job = Job(State.Processing);
        job.RunId = Guid.NewGuid();
        var jobId = await SeedAsync(job);
        await using var host = BuildHost();
        await using var scope = host.Services.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IJobCommandService>().DeleteJob(jobId);

        var saved = await ReadAsync(jobId);
        saved.CancellationMode.ShouldBe(CancellationMode.Graceful);
        saved.RunId.ShouldBe(job.RunId);
        _guard.GuardedSaves.ShouldBe(1);
        _guard.Violations.ShouldBeEmpty();
    }

    // The same for a cancel (#477): a tracked update of a running job, guarded on its run's id.
    [TimedFact]
    public async Task CancelJob_ProcessingJobWithARunId_RequestsCancellationUnderItsRowLock()
    {
        var job = Job(State.Processing);
        job.RunId = Guid.NewGuid();
        var jobId = await SeedAsync(job);
        await using var host = BuildHost();
        await using var scope = host.Services.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IJobCommandService>().CancelJob(jobId);

        var saved = await ReadAsync(jobId);
        saved.CancellationMode.ShouldBe(CancellationMode.GracefulFail);
        saved.RunId.ShouldBe(job.RunId);
        _guard.GuardedSaves.ShouldBe(1);
        _guard.Violations.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task RequeueJob_FailedChildOfACompletedBatch_SavesTheJobAndItsParentUnderTheirRowLocks()
    {
        var parent = Job(State.Completed, JobKind.Batch);
        var child = Job(State.Failed);
        child.ParentJobId = parent.Id;
        await SeedAsync(parent, child);
        await using var host = BuildHost();
        await using var scope = host.Services.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IJobCommandService>().RequeueJob(child.Id);

        (await ReadAsync(child.Id)).CurrentState.ShouldBe(State.Enqueued);
        (await ReadAsync(parent.Id)).JobCount.ShouldBe(1);
        _guard.GuardedSaves.ShouldBe(2);
        _guard.Violations.ShouldBeEmpty();
    }

    // Set-based too, its parents included.
    [TimedFact]
    public async Task BulkRequeueJobs_FailedChildrenOfTwoBatches_SavesNoTrackedJob()
    {
        var first = Job(State.Completed, JobKind.Batch);
        var second = Job(State.Completed, JobKind.Batch);
        var children = new[] { Job(State.Failed), Job(State.Failed) };
        children[0].ParentJobId = first.Id;
        children[1].ParentJobId = second.Id;
        await SeedAsync([first, second, .. children]);
        await using var host = BuildHost();
        await using var scope = host.Services.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IJobCommandService>()
            .BulkRequeueJobs([.. children.Select(x => x.Id)]);

        result.Succeeded.ShouldBe(2);
        (await ReadAsync(first.Id)).JobCount.ShouldBe(1);
        (await ReadAsync(second.Id)).JobCount.ShouldBe(1);
        _guard.GuardedSaves.ShouldBe(0);
        _guard.Violations.ShouldBeEmpty();
    }

    // Set-based (ExecuteUpdateAsync): no tracked job is saved, so no concurrency predicate is involved at all.
    [TimedFact]
    public async Task BulkDeleteJobs_FailedAndProcessingJobs_SavesNoTrackedJob()
    {
        var failed = Job(State.Failed);
        var running = Job(State.Processing);
        running.RunId = Guid.NewGuid();
        await SeedAsync(failed, running);
        await using var host = BuildHost();
        await using var scope = host.Services.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IJobCommandService>().BulkDeleteJobs([failed.Id, running.Id]);

        result.Succeeded.ShouldBe(2);
        _guard.GuardedSaves.ShouldBe(0);
        _guard.Violations.ShouldBeEmpty();
    }

    // The guard itself: a tracked job read without the lock and saved is reported. Without this, a guard that
    // recorded nothing would pass every test above.
    [TimedFact]
    public async Task SaveChanges_TrackedJobReadWithoutTheRowLock_IsReported()
    {
        var jobId = await SeedAsync(Job(State.Failed));
        await using var host = BuildHost();
        await using var scope = host.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
        var job = await context.Set<Job>().SingleAsync(x => x.Id == jobId, Ct);
        job.Queue = "elsewhere";

        await context.SaveChangesAsync(Ct);

        _guard.Violations.ShouldHaveSingleItem().ShouldContain(jobId.ToString());
    }

    private static Job Job(State state, JobKind kind = JobKind.Job) => new()
    {
        Id = Guid.NewGuid(),
        Kind = kind,
        CurrentState = state,
        CreateTime = DateTime.UtcNow,
        ScheduleTime = DateTime.UtcNow,
        Queue = "default",
    };

    private AddWarpOnlyTestHost BuildHost() => AddWarpOnlyTestHost.Build(_fixture, configureServices: _guard.Install);

    private async Task<Guid> SeedAsync(params Job[] jobs)
    {
        await using var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(jobs);
        await ctx.SaveChangesAsync(Ct);

        return jobs[0].Id;
    }

    private async Task<Job> ReadAsync(Guid jobId)
    {
        await using var ctx = _fixture.CreateContext();

        return await ctx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, Ct);
    }
}
