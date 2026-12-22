using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Worker;

// Single-worker mode, a handler that returned and a finalizing write that fails transiently (#547). The write is
// retried as the dispatcher retries its completion flush; a failure that outlasts the retries leaves the job
// Processing for StaleJobRecovery. Either way the job never ends Failed because of its own completion write. The
// case where the write fails once and then goes through is in WorkerPathLockstepTests (both modes).
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class TransientFinalizingWriteTestsBase : IntegrationTestBase
{
    // The first write and the three retries every write gets.
    private const int Tries = 4;

    protected TransientFinalizingWriteTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    // The COMMIT reached the database and its reply was lost. The retry finds the run id gone and is discarded: the
    // job is Completed once, with one terminal row, and is never requeued or failed. Its counters are not counted,
    // as in dispatcher mode, where the retried statement writes nothing.
    [TimedFact]
    public async Task GetAndProcessJob_CompletionCommittedAndItsReplyLost_IsCompletedOnce()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var replyLost = new ReplyLostAfterTheCompletionCommits();
        Guid jobId;
        await using (var server = await StartSingleWorkerAsync(replyLost))
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new UnitRequest());
            await publisher.SaveChangesAsync(ct);

            await replyLost.Fired.Task.WaitAsync(ct);
        }

        await using var ctx = Fixture.CreateContext();
        var job = await ctx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, ct);
        job.CurrentState.ShouldBe(State.Completed);
        job.RunId.ShouldBeNull();
        job.CurrentWorkerId.ShouldBeNull();

        var events = await EventsOf(ctx, jobId);
        events.Count(x => x is "Completed" or "Failed" or "Deleted").ShouldBe(1);
        events.ShouldContain("Completed");
        events.ShouldNotContain("Requeued");
        (await CountedAsync(ctx, "stats:failed")).ShouldBe(0);
    }

    // The write fails every time. The worker retries past the three retries every write gets, for as long as the job's
    // lease holds (half of InvisibilityTimeout after its keep-alive), then leaves the job Processing, its row as the
    // claim left it, for StaleJobRecovery (off here), and takes the next job: no Failed row, nothing counted.
    [TimedFact]
    public async Task GetAndProcessJob_CompletionWriteFailsUntilTheLeaseEnds_LeavesTheJobProcessingAndTakesTheNext()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var failing = new CompletionSaveFailsTransiently();
        Guid jobId;
        Guid nextId;
        await using (var server = await StartSingleWorkerAsync(failing, invisibilityTimeout: TimeSpan.FromSeconds(4)))
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new UnitRequest());
            failing.JobId = jobId;
            await publisher.SaveChangesAsync(ct);
            await failing.FirstFailure.Task.WaitAsync(ct);

            // One worker: it reaches this job only once it has given up on the first one's write.
            nextId = await publisher.Enqueue(new UnitRequest());
            await publisher.SaveChangesAsync(ct);
            await WarpTestServer.WaitUntil(
                "the next job is Completed",
                async () =>
                {
                    await using var read = server.CreateContext();

                    return await read.Set<Job>()
                        .AsNoTracking()
                        .AnyAsync(x => x.Id == nextId && x.CurrentState == State.Completed, ct);
                },
                ct: ct);
        }

        await using var ctx = Fixture.CreateContext();
        var job = await ctx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, ct);
        job.CurrentState.ShouldBe(State.Processing);
        job.RunId.ShouldNotBeNull("the row is still the claim's, for StaleJobRecovery");
        failing.Calls.ShouldBeGreaterThan(Tries, "the write was retried past the three retries while the lease held");

        var events = await EventsOf(ctx, jobId);
        events.ShouldNotContain("Completed");
        events.ShouldNotContain("Failed");
        (await CountedAsync(ctx, "stats:failed")).ShouldBe(0);

        // Written when the host stopped: the next job's completion only, nothing for the stuck job's unwritten ending.
        (await CountedAsync(ctx, "stats:succeeded")).ShouldBe(1);
    }

    // The write fails once and goes through at the retry: one handler run, so one execution on the meters, not one
    // per finalizing attempt.
    [TimedFact]
    public async Task GetAndProcessJob_CompletionWriteFailsOnceThenGoesThrough_RecordsOneExecution()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var application = $"transient-write-{Guid.NewGuid():N}";
        var failing = new CompletionSaveFailsTransiently(failures: 1);
        var executions = new List<string?>();
        using var listener = CaptureExecutions(application, executions);
        Guid jobId;
        await using (var server = await StartSingleWorkerAsync(failing, application))
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new UnitRequest());
            await publisher.SaveChangesAsync(ct);

            await WarpTestServer.WaitUntil(
                "the job is Completed",
                async () =>
                {
                    await using var read = server.CreateContext();

                    return await read.Set<Job>()
                        .AsNoTracking()
                        .AnyAsync(x => x.Id == jobId && x.CurrentState == State.Completed, ct);
                },
                ct: ct);
        }

        failing.Calls.ShouldBe(1, "the first write failed and the retry went through");
        lock (executions)
        {
            executions.ShouldBe(["succeeded"]);
        }
    }

    private static MeterListener CaptureExecutions(string application, List<string?> outcomes)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                // By name: the instrument is published while WarpTelemetry's fields are being set, so a reference
                // comparison can see its field still null.
                if (string.Equals(instrument.Meter.Name, "Warp", StringComparison.Ordinal)
                    && string.Equals(instrument.Name, "warp.job.execution.total", StringComparison.Ordinal))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? outcome = null;
            var mine = false;
            foreach (var tag in tags)
            {
                mine |= string.Equals(tag.Key, WarpTelemetryAttributes.MeterApplication, StringComparison.Ordinal)
                    && string.Equals(tag.Value as string, application, StringComparison.Ordinal);
                if (string.Equals(tag.Key, WarpTelemetryAttributes.JobMeterOutcome, StringComparison.Ordinal))
                {
                    outcome = tag.Value as string;
                }
            }

            if (mine)
            {
                lock (outcomes)
                {
                    outcomes.Add(outcome);
                }
            }
        });
        listener.Start();

        return listener;
    }

    private static async Task<List<string>> EventsOf(TestContext ctx, Guid jobId) =>
        await ctx.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .Select(x => x.EventType)
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);

    // Pending Counter rows and folded Statistic rows together: the host's stop wrote its buffer.
    private static async Task<long> CountedAsync(TestContext ctx, string key)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var counters = await ctx.Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key == key)
            .SumAsync(x => (long)x.Value, ct);
        var statistics = await ctx.Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key == key)
            .SumAsync(x => x.Value, ct);

        return counters + statistics;
    }

    private Task<WarpTestServer> StartSingleWorkerAsync(IInterceptor fault, string? applicationName = null, TimeSpan? invisibilityTimeout = null) =>
        WarpTestServer.StartAsync(
            Fixture,
            config =>
            {
                config.WorkerCount = 1;
                config.ApplicationName = applicationName;

                // The single worker finalizes through EF, where the fault goes in; the dispatcher's flush retries
                // the same failure (CompletionBatchTests.FlushAsync_TransientDbExceptionOnTheFirstAttempt_*).
                config.UseDispatcher = false;

                // No monitor tick and no recovery during the test: only the finalizing write touches the row. A short
                // InvisibilityTimeout bounds the write's retries (half of it after the claim's keep-alive).
                config.LogFlushInterval = TimeSpan.FromMinutes(1);
                config.CancellationCheckInterval = invisibilityTimeout is null ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(1);
                config.InvisibilityTimeout = invisibilityTimeout ?? TimeSpan.FromHours(1);
                config.StaleJobRecoveryInterval = null;
            },
            services => services.AddServerContextInterceptor(fault));

    private static bool Completing(DbContext? context) =>
        context?.ChangeTracker
            .Entries<Job>()
            .Any(x => x.Entity.CurrentState == State.Completed) == true;

    // Throws, once, after the transaction that writes the job Completed has committed.
    private sealed class ReplyLostAfterTheCompletionCommits : DbTransactionInterceptor
    {
        private int _fired;

        public TaskCompletionSource Fired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Completing(eventData.Context) && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                Fired.TrySetResult();

                throw new InjectedTransientDbException("Injected: the reply to the COMMIT was lost");
            }

            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    // Fails the saves that write a job Completed (every one, or the first `failures`; only JobId's once it is set), as EF
    // reports a transient provider error.
    private sealed class CompletionSaveFailsTransiently(int failures = int.MaxValue) : SaveChangesInterceptor
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public TaskCompletionSource FirstFailure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Guid? JobId { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Completing(eventData.Context) && IsTheJob(eventData.Context) && Volatile.Read(ref _calls) < failures)
            {
                Interlocked.Increment(ref _calls);
                FirstFailure.TrySetResult();

                throw new DbUpdateException("Injected: the completion write failed", new InjectedTransientDbException());
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        private bool IsTheJob(DbContext? context) =>
            JobId is not { } jobId
            || context?.ChangeTracker.Entries<Job>().Any(x => x.Entity.Id == jobId) == true;
    }
}
