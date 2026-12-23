using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Helper;
using Warp.Core.Retry;
using Warp.Core.Services;
using Warp.Core.Testing;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Testing;

// IWarpJobRunner as an application's test uses it: the server registered, Warp's hosted services removed, so nothing
// claims a job but the runner, and each call runs one job to the end of its attempt.
[GenerateDatabaseTests]
public abstract class WarpJobRunnerTestsBase : IntegrationTestBase
{
    protected WarpJobRunnerTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    [TimedFact]
    public async Task RunNextAsync_EnqueuedJob_RunsItsHandlerAndReturnsCompleted()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var counter = new CounterService();
        await using var server = await StartAsync(services => services.AddSingleton(counter));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new CounterRequest());
        await publisher.SaveChangesAsync(ct);

        var outcome = await server.JobRunner.RunNextAsync<CounterRequest>(ct);

        outcome.ShouldBe(new(jobId, State.Completed));
        counter.Counter.ShouldBe(1);
        (await StateOf(jobId)).ShouldBe(State.Completed);
    }

    [TimedFact]
    public async Task RunNextAsync_OlderJobOfAnotherTypeInTheSameQueue_RunsOnlyTheRequestedType()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var older = await publisher.Enqueue(new ThrowExceptionRequest());
        var requested = await publisher.Enqueue(new UnitRequest());
        await publisher.SaveChangesAsync(ct);

        var outcome = await server.JobRunner.RunNextAsync<UnitRequest>(ct);

        outcome.ShouldBe(new(requested, State.Completed));
        (await StateOf(older)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RunNextAsync_TwoJobsOfTheType_RunsTheOlderOneFirst()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var later = await publisher.Enqueue(new UnitRequest(), new JobParameters { ScheduleTime = DateTime.UtcNow.AddSeconds(-1) });
        var earlier = await publisher.Enqueue(new UnitRequest(), new JobParameters { ScheduleTime = DateTime.UtcNow.AddSeconds(-2) });
        await publisher.SaveChangesAsync(ct);

        var outcome = await server.JobRunner.RunNextAsync<UnitRequest>(ct);

        outcome.JobId.ShouldBe(earlier);
        (await StateOf(later)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RunNextAsync_FailingHandlerWithAnImmediateRetry_LeavesItEnqueuedAndTheNextCallFailsIt()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new ThrowExceptionRequest(), new JobParameters().WithRetry(1, [0]));
        await publisher.SaveChangesAsync(ct);

        var first = await server.JobRunner.RunNextAsync<ThrowExceptionRequest>(ct);
        var second = await server.JobRunner.RunNextAsync<ThrowExceptionRequest>(ct);

        first.ShouldBe(new(jobId, State.Enqueued));
        second.ShouldBe(new(jobId, State.Failed));
    }

    [TimedFact]
    public async Task RunNextAsync_FailingHandlerWithADelayedRetry_LeavesItScheduled()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new ThrowExceptionRequest(), new JobParameters().WithRetry(1, [3600]));
        await publisher.SaveChangesAsync(ct);

        var outcome = await server.JobRunner.RunNextAsync<ThrowExceptionRequest>(ct);

        outcome.ShouldBe(new(jobId, State.Scheduled));
    }

    [TimedFact]
    public async Task RunNextAsync_NoWaitingJobOfTheType_ThrowsNamingWhatThereIsAndChangesNothing()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var scheduled = await publisher.Enqueue(new UnitRequest(), new JobParameters { ScheduleTime = DateTime.UtcNow.AddHours(1) });
        await publisher.SaveChangesAsync(ct);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => server.JobRunner.RunNextAsync<UnitRequest>(ct));

        error.Message.ShouldContain(typeof(UnitRequest).FullName!);
        error.Message.ShouldContain("1 Scheduled in queue 'default'");
        (await StateOf(scheduled)).ShouldBe(State.Scheduled);
    }

    [TimedFact]
    public async Task RunNextAsync_NoJobOfTheTypeAtAll_ThrowsAskingWhetherItWasSaved()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();

        var error = await Should.ThrowAsync<InvalidOperationException>(() => server.JobRunner.RunNextAsync<UnitRequest>(ct));

        error.Message.ShouldContain("SaveChangesAsync");
    }

    [TimedFact]
    public async Task RunNextAsync_JobInAQueueNoWorkerGroupDrains_ThrowsAndLeavesItEnqueued()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new UnitRequest(), "nobody-drains-this");
        await publisher.SaveChangesAsync(ct);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => server.JobRunner.RunNextAsync<UnitRequest>(ct));

        error.Message.ShouldContain("1 Enqueued in queue 'nobody-drains-this'");
        (await StateOf(jobId)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RunNextAsync_CompletedJob_WritesItsCountersAndLogRows()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new UnitRequest());
        await publisher.SaveChangesAsync(ct);

        await server.JobRunner.RunNextAsync<UnitRequest>(ct);

        await using var ctx = Fixture.CreateContext();
        var events = await ctx.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .Select(x => x.EventType)
            .ToListAsync(ct);
        events.ShouldContain(JobLogEventTypes.Processing);
        events.ShouldContain(JobLogEventTypes.Completed);
        var succeeded = await ctx.Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key == "stats:succeeded")
            .SumAsync(x => x.Value, ct);
        succeeded.ShouldBe(1);
    }

    [TimedFact]
    public async Task RunNextAsync_OldestJobClaimedByAnotherCallerAfterThePick_RunsTheNextOne()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var takeFirst = new ClaimBeforeTheRunner(Fixture);
        await using var server = await StartAsync(services => services.AddServerContextInterceptor(takeFirst));
        var publisher = server.CreatePublisher();
        var first = await publisher.Enqueue(new UnitRequest(), new JobParameters { ScheduleTime = DateTime.UtcNow.AddSeconds(-2) });
        var second = await publisher.Enqueue(new UnitRequest(), new JobParameters { ScheduleTime = DateTime.UtcNow.AddSeconds(-1) });
        await publisher.SaveChangesAsync(ct);
        takeFirst.Arm(first);

        var outcome = await server.JobRunner.RunNextAsync<UnitRequest>(ct);

        takeFirst.Fired.ShouldBeTrue("the other caller's claim did not land between the pick and the claim");
        outcome.ShouldBe(new(second, State.Completed));
        (await StateOf(first)).ShouldBe(State.Processing);
    }

    [TimedFact]
    public async Task RunNextAsync_ReadOfTheClaimedRowFails_LeavesTheJobEnqueued()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var failRead = new FailTheReadAfterTheClaim();
        await using var server = await StartAsync(services => services.AddServerContextInterceptor(failRead));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new UnitRequest());
        await publisher.SaveChangesAsync(ct);
        failRead.Arm();

        await Should.ThrowAsync<InvalidOperationException>(() => server.JobRunner.RunNextAsync<UnitRequest>(ct));

        failRead.Fired.ShouldBeTrue("the read after the claim was not failed");
        (await StateOf(jobId)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RunNextAsync_CancelledWhileTheHandlerRuns_CancelsTheHandlerAndReturnsOnceTheJobIsWritten()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(services => services.AddSingleton(barrier));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BarrierRequest(), new JobParameters().WithRetry(0));
        await publisher.SaveChangesAsync(ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var run = server.JobRunner.RunNextAsync<BarrierRequest>(cancel.Token);
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the handler never started");
        await cancel.CancelAsync();

        // The handler waits on its own token and nothing releases it: only the cancel ends it.
        await Should.ThrowAsync<OperationCanceledException>(() => run);
        (await StateOf(jobId)).ShouldBe(State.Failed);
        await using var ctx = Fixture.CreateContext();
        var cancelled = await ctx.Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key == "stats:failed-cancelled")
            .SumAsync(x => x.Value, ct);
        cancelled.ShouldBe(1);
    }

    [TimedFact]
    public async Task RunNextAsync_CancelledBeforeTheClaim_ThrowsAndLeavesTheJobUntouched()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new UnitRequest());
        await publisher.SaveChangesAsync(ct);
        await using var ctx = Fixture.CreateContext();
        var logsBefore = await ctx.Set<JobLog>().AsNoTracking().CountAsync(x => x.JobId == jobId, ct);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => server.JobRunner.RunNextAsync<UnitRequest>(cancel.Token));

        var job = await ctx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, ct);
        job.CurrentState.ShouldBe(State.Enqueued);
        job.CurrentWorkerId.ShouldBeNull();
        job.RunId.ShouldBeNull();
        job.LastKeepAlive.ShouldBeNull();
        (await ctx.Set<JobLog>().AsNoTracking().CountAsync(x => x.JobId == jobId, ct)).ShouldBe(logsBefore);
    }

    [TimedFact]
    public async Task RunNextAsync_HandlerPublishesAJobOfItsOwnType_RunsOnlyTheOneItPicked()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new PublishOneOfItsOwnTypeRequest());
        await publisher.SaveChangesAsync(ct);

        var outcome = await server.JobRunner.RunNextAsync<PublishOneOfItsOwnTypeRequest>(ct);

        outcome.ShouldBe(new(jobId, State.Completed));
        await using var ctx = Fixture.CreateContext();
        var published = await ctx.Set<Job>().AsNoTracking().Where(x => x.Id != jobId).SingleAsync(ct);
        published.Type.ShouldBe(typeof(PublishOneOfItsOwnTypeRequest).AssemblyQualifiedName);
        published.CurrentState.ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RunNextAsync_OlderMessageRowOfTheType_RunsTheJobRow()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        var messageId = Guid.NewGuid();
        await using (var seed = Fixture.CreateContext())
        {
            seed.Set<Job>().Add(new Job
            {
                Id = messageId,
                Kind = JobKind.Message,
                CurrentState = State.Enqueued,
                Type = typeof(UnitRequest).AssemblyQualifiedName,
                Message = "{}",
                CreateTime = DateTime.UtcNow.AddMinutes(-1),
                ScheduleTime = DateTime.UtcNow.AddMinutes(-1),
                Queue = "default",
            });
            await seed.SaveChangesAsync(ct);
        }

        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new UnitRequest());
        await publisher.SaveChangesAsync(ct);

        var outcome = await server.JobRunner.RunNextAsync<UnitRequest>(ct);

        outcome.ShouldBe(new(jobId, State.Completed));
        (await StateOf(messageId)).ShouldBe(State.Enqueued);
    }

    [TimedFact]
    public async Task RunNextAsync_OverlappingCalls_TheSecondStartsOnlyOnceTheFirstHasWrittenItsJob()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(services => services.AddSingleton(barrier));
        var publisher = server.CreatePublisher();
        var first = await publisher.Enqueue(new BarrierRequest(), new JobParameters { ScheduleTime = DateTime.UtcNow.AddSeconds(-2) });
        var second = await publisher.Enqueue(new BarrierRequest(), new JobParameters { ScheduleTime = DateTime.UtcNow.AddSeconds(-1) });
        await publisher.SaveChangesAsync(ct);

        var runFirst = server.JobRunner.RunNextAsync<BarrierRequest>(ct);
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the first handler never started");
        var runSecond = server.JobRunner.RunNextAsync<BarrierRequest>(ct);
        barrier.CanFinish.Release();

        // The second handler starts only after the first call has written its job and returned.
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the second handler never started");
        (await StateOf(first)).ShouldBe(State.Completed);
        barrier.CanFinish.Release();
        (await runFirst).ShouldBe(new(first, State.Completed));
        (await runSecond).ShouldBe(new(second, State.Completed));
    }

    private Task<WarpTestServer> StartAsync(Action<IServiceCollection>? configureServices = null) =>
        WarpTestServer.StartAsync(
            Fixture,
            configure: null,
            services =>
            {
                configureServices?.Invoke(services);
                services.RemoveWarpHostedServices();
            });

    private async Task<State> StateOf(Guid jobId)
    {
        await using var ctx = Fixture.CreateContext();

        return await ctx.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .Select(x => x.CurrentState)
            .SingleAsync(Xunit.TestContext.Current.CancellationToken);
    }

    // Another caller's claim of the armed job, landing after the runner picked it and before its claim begins: the pick
    // is the first query the runner's server context runs once armed, and its reader is disposed before the claim's
    // transaction (and, on SQLite, Warp's write gate) is taken.
    private sealed class ClaimBeforeTheRunner(IDatabaseFixture fixture) : DbCommandInterceptor
    {
        // Boxed, so arming and firing exchange it atomically.
        private object? _jobId;

        public bool Fired { get; private set; }

        public void Arm(Guid jobId) => _jobId = jobId;

        public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            if (Interlocked.Exchange(ref _jobId, null) is Guid jobId)
            {
                using var ctx = fixture.CreateContext();
                ctx.Set<Job>()
                    .Where(x => x.Id == jobId)
                    .ExecuteUpdate(x => x.SetProperty(p => p.CurrentState, State.Processing));
                Fired = true;
            }

            return result;
        }
    }

    // Fails the first query after the armed claim: the read of the claimed row.
    private sealed class FailTheReadAfterTheClaim : DbCommandInterceptor
    {
        private int _state;

        public bool Fired { get; private set; }

        public void Arm() => Volatile.Write(ref _state, 1);

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.CompareExchange(ref _state, 2, 1);

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _state, 3, 2) == 2)
            {
                Fired = true;
                throw new InvalidOperationException("The read of the claimed row failed on purpose");
            }

            return ValueTask.FromResult(result);
        }
    }
}
