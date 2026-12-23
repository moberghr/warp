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
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Events;
using Warp.Core.Notifications;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.Observability;
using Warp.Worker;

namespace Warp.Tests.Worker;

[GenerateDatabaseTests]
public abstract class CompletionBatchTestsBase : IAsyncLifetime
{
    // Counter increments are summed here rather than written as rows. Tests that assert on
    // Counter/Statistic rows flush it with TestTasks.FlushCountersAsync before reading.
    private readonly WarpCounterBuffer _counterBuffer = new();

    private readonly IDatabaseFixture _fixture;
    private readonly BatchTestTimeProvider _time = new(new DateTime(2026, 4, 17, 10, 0, 0, DateTimeKind.Utc));

    protected CompletionBatchTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private IServiceScopeFactory CreateScopeFactory()
    {
        var services = new ServiceCollection();
        services.AddScoped<TestContext>(_ => _fixture.CreateContext());
        services.AddTestServerContext<TestContext>();
        var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IServiceScopeFactory>();
    }

    private static readonly IDatabaseExceptionClassifier NoDeadlocks = new NoDeadlockClassifier();

    // The provider's own statement, as WarpDispatcherWorker passes it.
    private static Task<IReadOnlyCollection<Guid>> CompleteJobs(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct) =>
        TestTasks.QueriesFor((TestContext)context).CompleteJobsAsync(context, jobs, owners, logs, ct);

    // The statement failing for any batch that holds one particular job: what a row the database
    // refuses looks like to the batch, which then has to isolate it.
    private static CompletionBatch.CompleteJobs FailingOn(Guid poisonId) =>
        (context, jobs, owners, logs, ct) => jobs.Any(x => x.Id == poisonId)
            ? throw new DbUpdateException("Injected failure: the database refused this job's completion")
            : CompleteJobs(context, jobs, owners, logs, ct);

    // Wraps the completion statement and records, for every write, the test phase it ran in: a write that
    // happened too early shows up as the wrong phase, without waiting to prove a negative.
    private sealed class PhaseRecorder(string initial)
    {
        private readonly List<string> _phases = [];
        private string _phase = initial;

        public string Phase
        {
            get => Volatile.Read(ref _phase);
            set => Volatile.Write(ref _phase, value);
        }

        public SemaphoreSlim Written { get; } = new(0);

        public IReadOnlyList<string> Phases
        {
            get
            {
                lock (_phases)
                {
                    return [.. _phases];
                }
            }
        }

        public CompletionBatch.CompleteJobs Wrap(CompletionBatch.CompleteJobs inner) =>
            async (context, jobs, owners, logs, ct) =>
            {
                lock (_phases)
                {
                    _phases.Add(Phase);
                }

                var written = await inner(context, jobs, owners, logs, ct);
                Written.Release();

                return written;
            };
    }

    private sealed class NoDeadlockClassifier : IDatabaseExceptionClassifier
    {
        public bool IsUniqueConstraintViolation(DbUpdateException ex) => false;

        public bool IsTransientDeadlock(Exception ex) => false;
    }

    private sealed class OnceTransientClassifier : IDatabaseExceptionClassifier
    {
        public int CallCount { get; private set; }

        public bool IsUniqueConstraintViolation(DbUpdateException ex) => false;

        public bool IsTransientDeadlock(Exception ex)
        {
            CallCount++;

            return CallCount == 1;
        }
    }

    private async Task<Job> InsertProcessingJob()
    {
        var ctx = _fixture.CreateContext();
        var job = new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Processing,
            Type = "test",
            Message = "{}",
            CreateTime = _time.GetUtcNow().UtcDateTime,
            ScheduleTime = _time.GetUtcNow().UtcDateTime,
            Queue = "default",
            CurrentWorkerId = Guid.NewGuid(),
            LastKeepAlive = _time.GetUtcNow().UtcDateTime,
        };
        ctx.Set<Job>().Add(job);
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        return job;
    }

    // The run as the worker records it before finalization clears the row's worker fields: the claim's
    // stamps on the inserted row, and a worker of its own.
    private static JobRunOwner OwnerOf(Job job) => JobRunOwner.Of(job, Guid.NewGuid());

    // A copy of the claimed row as one run of it holds it: what the worker of that run finalizes.
    private static Job RunOf(Job row, Guid runId) => new()
    {
        Id = row.Id,
        Kind = row.Kind,
        CurrentState = State.Processing,
        Type = row.Type,
        Message = row.Message,
        CreateTime = row.CreateTime,
        ScheduleTime = row.ScheduleTime,
        Queue = row.Queue,
        CurrentWorkerId = row.CurrentWorkerId,
        LastKeepAlive = row.LastKeepAlive,
        RunId = runId,
    };

    // A completion for a job with no row.
    private static PendingCompletion Phantom()
    {
        var job = new Job { Id = Guid.NewGuid() };

        return new PendingCompletion(job, OwnerOf(job), [], []);
    }

    private static PendingCompletion MakeEntry(Job job)
    {
        var owner = OwnerOf(job);
        job.CurrentState = State.Completed;
        job.CurrentWorkerId = null;
        job.LastKeepAlive = null;
        job.ExpireAt = DateTime.UtcNow.AddHours(1);

        var counters = new List<Counter>
        {
            new() { Key = "stats:succeeded", Value = 1 },
            new() { Key = "stats:succeeded:2026-04-17-10", Value = 1 },
        };
        var logs = new List<JobLog>
        {
            new()
            {
                JobId = job.Id,
                EventType = "Completed",
                Timestamp = DateTime.UtcNow,
                Level = "Information",
                Message = $"Job {job.Id} completed",
            },
        };
        return new PendingCompletion(job, owner, counters, logs);
    }

    private ErrorOccurrence OccurrenceOf(Job job) =>
        ErrorOccurrenceFactory.FromException(
            ErrorSource.Job,
            new InvalidOperationException("boom"),
            "TestRequest",
            job.TraceId,
            application: null,
            _time.GetUtcNow().UtcDateTime,
            jobId: job.Id);

    // As WarpDispatcherWorker hands over an attempt that failed with a retry to come.
    private static PendingCompletion MakeRetriedEntry(Job job)
    {
        var owner = OwnerOf(job);
        var ifCancelled = new PendingCancellation(job.ScheduleTime, job.HandlerType, RetriedTimes: 0, DurationMs: 1, owner.WorkerId, TimeSpan.FromHours(1));
        job.CurrentState = State.Scheduled;
        job.ScheduleTime = job.ScheduleTime.AddHours(1);
        job.CurrentWorkerId = null;
        job.LastKeepAlive = null;

        return new PendingCompletion(
            job,
            owner,
            [new Counter { Key = "stats:requeued", Value = 1 }],
            [
                new JobLog { JobId = job.Id, EventType = "Failed", Timestamp = DateTime.UtcNow, Level = "Error", Message = "Boom" },
                new JobLog { JobId = job.Id, EventType = "Scheduled", Timestamp = DateTime.UtcNow, Level = "Information", Message = "Retry scheduled" },
            ],
            IfCancelled: ifCancelled);
    }

    // #490, and its cost: a job deleted while it ran takes a second statement of its own, and the other jobs of
    // its batch are written and counted once.
    [TimedTheory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task FlushAsync_RetriedJobBesideACompletedOne_IsWrittenAsDeletedOnlyWhenItWasCancelled(bool cancelled, int statements)
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var completed = await InsertProcessingJob();
        var retried = await InsertProcessingJob();
        if (cancelled)
        {
            await _fixture.CreateContext().Set<Job>()
                .Where(x => x.Id == retried.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.CancellationMode, CancellationMode.Graceful), ct);
        }

        var recorder = new PhaseRecorder("flush");
        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 50, flushInterval: TimeSpan.FromMinutes(5), _counterBuffer, recorder.Wrap(CompleteJobs));
        batch.Add(MakeEntry(completed));
        batch.Add(MakeRetriedEntry(retried));

        // Act
        var flushed = await batch.FlushAsync();

        // Assert
        recorder.Phases.Count.ShouldBe(statements);
        flushed.Settled.Contains(retried.Id).ShouldBe(cancelled);

        await using var context = _fixture.CreateContext();
        var states = await context.Set<Job>()
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Id, x => x.CurrentState, ct);
        states[completed.Id].ShouldBe(State.Completed);
        states[retried.Id].ShouldBe(cancelled ? State.Deleted : State.Scheduled);

        var events = await context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == retried.Id)
            .Select(x => x.EventType)
            .ToListAsync(ct);
        events.ShouldBe(["Failed", cancelled ? "Cancelled" : "Scheduled"], ignoreOrder: true);

        var counted = _counterBuffer.Drain().ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        counted["stats:succeeded"].ShouldBe(1);
        counted.ContainsKey("stats:deleted").ShouldBe(cancelled);
        counted.ContainsKey("stats:requeued").ShouldBe(!cancelled);
    }

    // A job taken back by StaleJobRecovery and claimed again by the same group can have both runs' completions in
    // one flush. Only the run that holds the row is written; the other writes no log row and counts nothing. One
    // statement carried both once, and since it returns job ids and inserts log rows by job id, the job got two
    // Completed rows and stats:succeeded one too many. Each order, since either run may be buffered first.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FlushAsync_TwoRunsOfOneJob_WritesAndCountsOnlyTheRunThatHoldsTheRow(bool staleFirst)
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var row = await InsertProcessingJob();
        var heldBy = Guid.NewGuid();
        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == row.Id)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.RunId, heldBy), ct);
        var other = await InsertProcessingJob();

        var statements = new List<Guid[]>();
        Task<IReadOnlyCollection<Guid>> Record(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken token)
        {
            statements.Add([.. jobs.Select(x => x.Id)]);

            return CompleteJobs(context, jobs, owners, logs, token);
        }

        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 50, flushInterval: TimeSpan.FromMinutes(5), _counterBuffer, Record);
        var stale = MakeEntry(RunOf(row, Guid.NewGuid()));
        var fresh = MakeEntry(RunOf(row, heldBy));
        batch.Add(staleFirst ? stale : fresh);
        batch.Add(MakeEntry(other));
        batch.Add(staleFirst ? fresh : stale);

        // Act
        await batch.FlushAsync();

        // Assert
        await using var context = _fixture.CreateContext();
        var written = await context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == row.Id)
            .SingleAsync(ct);
        written.CurrentState.ShouldBe(State.Completed);
        written.RunId.ShouldBeNull();

        var events = await context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == row.Id)
            .Select(x => x.EventType)
            .ToListAsync(ct);
        events.ShouldBe(["Completed"]);

        var counted = _counterBuffer.Drain().ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        counted["stats:succeeded"].ShouldBe(2, "the run that held the row and the other job; never the stale run");

        // The other job went with the first of the two runs, the second run in a statement of its own.
        statements.Count.ShouldBe(2);
        statements[0].ShouldBe([row.Id, other.Id], ignoreOrder: true);
        statements[1].ShouldBe([row.Id]);
    }

    [TimedFact]
    public async Task SlotReleased_GroupIdleButTheNextJobClaimedBeforeTheWorkerSaysSo_WritesTheCompletion()
    {
        // Arrange — one slot, no prefetch, and a flush timer far beyond the test: only the idle trigger can
        // write this completion. Found on CI: the dispatcher, woken by the freed slot, claimed the next job
        // before the worker told the flusher the group was idle, so the flusher read a busy group and left
        // the completion for the timer.
        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 50, flushInterval: TimeSpan.FromMinutes(5), _counterBuffer, CompleteJobs);
        var availability = new DispatcherWorkerAvailability(workerCount: 1, prefetchCount: 0);
        var flusher = new CompletionFlusher<TestContext>(batch, availability, _time, new ServerTaskSignals<TestContext>(), new NullNotificationTransport(), NullLogger.Instance, DispatcherDiagnostics.GroupTag(Guid.Empty));
        flusher.Start();
        var job = await InsertProcessingJob();
        availability.Reserve(1);
        await flusher.AddAsync(MakeEntry(job));

        // Act — the worker returns its slot, the dispatcher claims the next job, then the worker reports.
        var remaining = availability.Release();
        availability.Reserve(1);
        flusher.SlotReleased(remaining);

        // Assert
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var state = State.Processing;
        while (DateTime.UtcNow < deadline)
        {
            state = await _fixture.CreateContext().Set<Job>()
                .Where(x => x.Id == job.Id)
                .Select(x => x.CurrentState)
                .SingleAsync(Xunit.TestContext.Current.CancellationToken);
            if (state == State.Completed)
            {
                break;
            }

            await Task.Yield();
        }

        await flusher.StopAsync(Xunit.TestContext.Current.CancellationToken);
        state.ShouldBe(State.Completed);
    }

    [TimedFact]
    public async Task SlotReleased_GroupWhoseLastClaimCameBackFull_HoldsTheCompletionUntilTheGroupIsIdle()
    {
        // Rule 6.13: nothing outstanding is not enough. A group whose last claim came back full is busy (with
        // prefetch off it runs dry between every two claims), so the worker returning its last slot writes
        // nothing; the dispatcher's short claim makes it idle, and only then is the buffer written. The fake
        // clock never moves, so the interval timer cannot write it either.
        var recorder = new PhaseRecorder("busy");
        var time = new FakeTimeProvider(_time.GetUtcNow());
        var batch = new CompletionBatch(CreateScopeFactory(), time, NullLogger.Instance, NoDeadlocks, batchSize: 50, flushInterval: TimeSpan.FromMilliseconds(100), _counterBuffer, recorder.Wrap(CompleteJobs));
        using var availability = new DispatcherWorkerAvailability(workerCount: 1, prefetchCount: 0);
        using var flusher = new CompletionFlusher<TestContext>(batch, availability, time, new ServerTaskSignals<TestContext>(), new NullNotificationTransport(), NullLogger.Instance, DispatcherDiagnostics.GroupTag(Guid.Empty));
        flusher.Start();
        var job = await InsertProcessingJob();
        availability.Reserve(1);
        availability.ClaimEnded(drained: false);
        await flusher.AddAsync(MakeEntry(job));

        // Act — the worker hands back the group's last slot.
        flusher.SlotReleased(availability.Release());

        // Assert — held and not due; then the next claim comes back empty and the group is idle.
        batch.Count.ShouldBe(1);
        flusher.IsDue().ShouldBeFalse("a busy group that ran dry was treated as idle");
        recorder.Phase = "idle";
        availability.ClaimEnded(drained: true);
        (await recorder.Written.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken)).ShouldBeTrue("the idle group's buffer was never written");
        await flusher.StopAsync(Xunit.TestContext.Current.CancellationToken);
        recorder.Phases.ShouldBe(["idle"]);
    }

    [TimedFact]
    public async Task Dispose_AfterStopWithACompletionTimerPending_EndsTheTimer()
    {
        // The buffer's interval timer is left pending once the final flush has taken its buffer; on a clock that never
        // moves it would hold the flusher for good. Disposing the flusher ends it.
        var time = new LiveTimerCountingTimeProvider(_time.GetUtcNow());
        var batch = new CompletionBatch(CreateScopeFactory(), time, NullLogger.Instance, NoDeadlocks, batchSize: 50, flushInterval: TimeSpan.FromMilliseconds(100), _counterBuffer, CompleteJobs);
        using var availability = new DispatcherWorkerAvailability(workerCount: 1, prefetchCount: 0);
        var flusher = new CompletionFlusher<TestContext>(batch, availability, time, new ServerTaskSignals<TestContext>(), new NullNotificationTransport(), NullLogger.Instance, DispatcherDiagnostics.GroupTag(Guid.Empty));
        flusher.Start();
        var job = await InsertProcessingJob();
        availability.Reserve(1);
        availability.ClaimEnded(drained: false);
        await flusher.AddAsync(MakeEntry(job));
        flusher.SlotReleased(availability.Release());
        time.LiveTimers.ShouldBe(1, "the buffer did not start its interval timer");
        await flusher.StopAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        flusher.Dispose();

        // Assert
        time.LiveTimers.ShouldBe(0);
    }

    [TimedFact]
    public async Task ClaimEnded_IdleGroupWithNothingBuffered_DoesNotMarkTheNextBurstsBufferDue()
    {
        // An idle group reports itself idle on every empty poll. A buffer's number stays the same until it is
        // drained, so marking the EMPTY buffer due marked the first buffer of the next burst due before it had
        // filled, and any wake (here an older buffer's timer) then wrote it early, a busy group included.
        var recorder = new PhaseRecorder("first");
        var time = new FakeTimeProvider(_time.GetUtcNow());
        var batch = new CompletionBatch(CreateScopeFactory(), time, NullLogger.Instance, NoDeadlocks, batchSize: 50, flushInterval: TimeSpan.FromMilliseconds(100), _counterBuffer, recorder.Wrap(CompleteJobs));
        using var availability = new DispatcherWorkerAvailability(workerCount: 1, prefetchCount: 0);
        using var flusher = new CompletionFlusher<TestContext>(batch, availability, time, new ServerTaskSignals<TestContext>(), new NullNotificationTransport(), NullLogger.Instance, DispatcherDiagnostics.GroupTag(Guid.Empty));
        flusher.Start();
        var ct = Xunit.TestContext.Current.CancellationToken;

        // A first buffer, written when the group goes idle; its timer (due at +100 ms) stays pending.
        availability.Reserve(1);
        availability.ClaimEnded(drained: false);
        await flusher.AddAsync(MakeEntry(await InsertProcessingJob()));
        flusher.SlotReleased(availability.Release());
        time.Advance(TimeSpan.FromMilliseconds(50));
        availability.ClaimEnded(drained: true);
        (await recorder.Written.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the first buffer was never written");

        // The idle group polls again with nothing buffered, then a burst starts: busy, one completion (its own
        // timer is due at +150 ms).
        availability.ClaimEnded(drained: true);
        availability.Reserve(1);
        availability.ClaimEnded(drained: false);
        await flusher.AddAsync(MakeEntry(await InsertProcessingJob()));

        // Act — the first buffer's timer fires (the fake clock runs its continuation inside Advance); that
        // buffer is already written.
        recorder.Phase = "stale timer";
        time.Advance(TimeSpan.FromMilliseconds(50));
        flusher.SlotReleased(availability.Release());

        // Assert — held and not due: a wake now would write nothing. Then still held until the group is idle.
        batch.Count.ShouldBe(1);
        flusher.IsDue().ShouldBeFalse("the idle report on the empty buffer marked the next burst's buffer due");
        recorder.Phase = "idle";
        availability.ClaimEnded(drained: true);
        (await recorder.Written.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the second buffer was never written");
        await flusher.StopAsync(ct);
        recorder.Phases.ShouldBe(["first", "idle"]);
    }

    [TimedFact]
    public async Task StopAsync_AWriteThatHangs_ReturnsWhenItsTokenFires()
    {
        // Arrange — the loop's write hangs on a database that never answers. Shutdown must not wait for it
        // past the host's shutdown token.
        var entered = new SemaphoreSlim(0);
        var release = new TaskCompletionSource();
        async Task<IReadOnlyCollection<Guid>> Hang(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct)
        {
            entered.Release();
            await release.Task.WaitAsync(ct);

            return [];
        }

        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 50, flushInterval: TimeSpan.FromMinutes(5), _counterBuffer, Hang);
        var availability = new DispatcherWorkerAvailability(workerCount: 1, prefetchCount: 0);
        var flusher = new CompletionFlusher<TestContext>(batch, availability, _time, new ServerTaskSignals<TestContext>(), new NullNotificationTransport(), NullLogger.Instance, DispatcherDiagnostics.GroupTag(Guid.Empty));
        flusher.Start();
        try
        {
            await flusher.AddAsync(MakeEntry(await InsertProcessingJob()));
            flusher.SlotReleased(0);
            (await entered.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken)).ShouldBeTrue("the write never started");

            // Act
            using var shutdown = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var stopping = flusher.StopAsync(shutdown.Token);

            // Assert
            (await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken))).ShouldBe(stopping, "StopAsync waited for the hung write past its token");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TimedFact]
    public async Task AddAsync_GroupHoldsTheBackpressureThreshold_WaitsUntilTheWriteInFlightEnds()
    {
        // Arrange — a threshold of four unwritten completions. The first is drained into
        // a write that hangs; the next three are buffered behind it and return at once; the fourth brings the
        // group to the threshold and must wait for the hung write, not grow the buffer further (#348).
        var entered = new SemaphoreSlim(0);
        var release = new TaskCompletionSource();
        async Task<IReadOnlyCollection<Guid>> Hang(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct)
        {
            entered.Release();
            await release.Task.WaitAsync(ct);

            return [];
        }

        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 1, flushInterval: TimeSpan.FromMinutes(5), _counterBuffer, Hang, backpressureThreshold: 4);
        var availability = new DispatcherWorkerAvailability(workerCount: 4, prefetchCount: 0);
        var flusher = new CompletionFlusher<TestContext>(batch, availability, _time, new ServerTaskSignals<TestContext>(), new NullNotificationTransport(), NullLogger.Instance, DispatcherDiagnostics.GroupTag(Guid.Empty));
        flusher.Start();
        try
        {
            await flusher.AddAsync(Phantom(), Xunit.TestContext.Current.CancellationToken);
            (await entered.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken)).ShouldBeTrue("the write never started");
            for (var i = 0; i < 3; i++)
            {
                // Below the threshold: returns without waiting for the hung write (a wait would time the test out).
                await flusher.AddAsync(Phantom(), Xunit.TestContext.Current.CancellationToken);
            }

            // Act
            var waiting = flusher.AddAsync(Phantom(), Xunit.TestContext.Current.CancellationToken).AsTask();

            // Assert
            waiting.IsCompleted.ShouldBeFalse("the worker took its next job with the group at the threshold");
            release.TrySetResult();
            (await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken))).ShouldBe(waiting, "the worker was not released when the write ended");
        }
        finally
        {
            release.TrySetResult();
            await flusher.StopAsync(Xunit.TestContext.Current.CancellationToken);
        }
    }

    [TimedFact]
    public async Task AddAsync_WaitingOnAHungWrite_ReturnsWhenTheWorkerStops()
    {
        // Arrange — the workers are stopped before the flusher, so a worker held by backpressure must let go
        // on its stopping token, or a hung database would hang the shutdown. Its completion stays buffered.
        var entered = new SemaphoreSlim(0);
        var release = new TaskCompletionSource();
        async Task<IReadOnlyCollection<Guid>> Hang(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct)
        {
            entered.Release();
            await release.Task.WaitAsync(ct);

            return [];
        }

        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 1, flushInterval: TimeSpan.FromMinutes(5), _counterBuffer, Hang, backpressureThreshold: 4);
        var availability = new DispatcherWorkerAvailability(workerCount: 4, prefetchCount: 0);
        var flusher = new CompletionFlusher<TestContext>(batch, availability, _time, new ServerTaskSignals<TestContext>(), new NullNotificationTransport(), NullLogger.Instance, DispatcherDiagnostics.GroupTag(Guid.Empty));
        flusher.Start();
        using var stopping = new CancellationTokenSource();
        try
        {
            await flusher.AddAsync(Phantom(), stopping.Token);
            (await entered.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken)).ShouldBeTrue("the write never started");
            for (var i = 0; i < 3; i++)
            {
                await flusher.AddAsync(Phantom(), stopping.Token);
            }

            var waiting = flusher.AddAsync(Phantom(), stopping.Token).AsTask();
            waiting.IsCompleted.ShouldBeFalse();

            // Act
            await stopping.CancelAsync();

            // Assert
            (await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken))).ShouldBe(waiting, "the stopping worker kept waiting on the hung write");
            batch.Count.ShouldBe(4);
        }
        finally
        {
            release.TrySetResult();
            await flusher.StopAsync(Xunit.TestContext.Current.CancellationToken);
        }
    }

    [TimedFact]
    public async Task StopAsync_ShutdownTokenAlreadyFired_StillWritesWhatIsBuffered()
    {
        // Arrange — the host's token has often fired by the time the workers have stopped; the final flush
        // has a budget of its own, or every completion still buffered is dropped.
        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 50, flushInterval: TimeSpan.FromMinutes(5), _counterBuffer, CompleteJobs);
        var availability = new DispatcherWorkerAvailability(workerCount: 1, prefetchCount: 0);
        var flusher = new CompletionFlusher<TestContext>(batch, availability, _time, new ServerTaskSignals<TestContext>(), new NullNotificationTransport(), NullLogger.Instance, DispatcherDiagnostics.GroupTag(Guid.Empty));
        flusher.Start();
        var job = await InsertProcessingJob();
        await flusher.AddAsync(MakeEntry(job));

        // Act
        await flusher.StopAsync(new CancellationToken(canceled: true));

        // Assert
        var state = await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == job.Id)
            .Select(x => x.CurrentState)
            .SingleAsync(Xunit.TestContext.Current.CancellationToken);
        state.ShouldBe(State.Completed);
    }

    [TimedFact]
    public async Task AddAsync_AfterStopAsync_WritesTheCompletion()
    {
        // Arrange — a handler that outlived the shutdown returns after the final flush: its completion must
        // not land in a buffer nothing will write.
        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 50, flushInterval: TimeSpan.FromMinutes(5), _counterBuffer, CompleteJobs);
        var availability = new DispatcherWorkerAvailability(workerCount: 1, prefetchCount: 0);
        var flusher = new CompletionFlusher<TestContext>(batch, availability, _time, new ServerTaskSignals<TestContext>(), new NullNotificationTransport(), NullLogger.Instance, DispatcherDiagnostics.GroupTag(Guid.Empty));
        flusher.Start();
        await flusher.StopAsync(Xunit.TestContext.Current.CancellationToken);
        var job = await InsertProcessingJob();

        // Act
        await flusher.AddAsync(MakeEntry(job));

        // Assert
        var state = await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == job.Id)
            .Select(x => x.CurrentState)
            .SingleAsync(Xunit.TestContext.Current.CancellationToken);
        state.ShouldBe(State.Completed);
    }

    [TimedFact]
    public async Task FlushAsync_MoreThanFourBatchesBuffered_WritesStatementsOfAtMostFourBatches()
    {
        // Arrange — completions keep arriving while a flush is written, so a buffer can hold more than its
        // size; one statement for all of them made the statement unbounded.
        var sizes = new List<int>();
        Task<IReadOnlyCollection<Guid>> Record(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct)
        {
            sizes.Add(jobs.Count);

            return CompleteJobs(context, jobs, owners, logs, ct);
        }

        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 2, flushInterval: TimeSpan.FromMinutes(5), _counterBuffer, Record);
        for (var i = 0; i < 9; i++)
        {
            batch.Add(MakeEntry(await InsertProcessingJob()));
        }

        // Act
        await batch.FlushAsync();

        // Assert
        sizes.ShouldBe([8, 1]);
    }

    [TimedFact]
    public async Task FlushAsync_PersistsAllBufferedCompletions_WhenSizeReached()
    {
        // Arrange
        var scopeFactory = CreateScopeFactory();
        var batch = new CompletionBatch(scopeFactory, _time, NullLogger.Instance, NoDeadlocks, batchSize: 3, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, CompleteJobs);

        var job1 = await InsertProcessingJob();
        var job2 = await InsertProcessingJob();
        var job3 = await InsertProcessingJob();

        batch.Add(MakeEntry(job1));
        batch.Add(MakeEntry(job2));
        batch.Add(MakeEntry(job3));

        batch.IsFull.ShouldBeTrue();

        // Act
        await batch.FlushAsync();
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());

        // Assert
        var ctx = _fixture.CreateContext();
        var jobs = await ctx.Set<Job>()
            .Where(x => x.Id == job1.Id || x.Id == job2.Id || x.Id == job3.Id)
            .OrderBy(x => x.Id)
            .AsNoTracking()
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
        jobs.Count.ShouldBe(3);
        foreach (var job in jobs)
        {
            job.CurrentState.ShouldBe(State.Completed);
            job.CurrentWorkerId.ShouldBeNull();
            job.LastKeepAlive.ShouldBeNull();
        }

        // Increments are summed per key before being written, so three completions produce TWO rows —
        // the lifetime total and its hourly bucket — each carrying 3, rather than six rows of 1.
        var counters = await ctx.Set<Counter>()
            .AsNoTracking()
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
        counters.Count.ShouldBe(2);
        counters.Sum(x => x.Value).ShouldBe(6);

        var logs = await ctx.Set<JobLog>()
            .Where(x => x.EventType == "Completed")
            .CountAsync(Xunit.TestContext.Current.CancellationToken);
        logs.ShouldBe(3);

        batch.Count.ShouldBe(0);
    }

    [TimedFact]
    public async Task FlushAsync_PersistsErrorOccurrence_ForFailedCompletion()
    {
        // Regression: dispatcher-mode failures must feed the error-grouping inbox (§8.29). The single-worker
        // path writes the ErrorOccurrence in FinalizeJobState; the dispatcher carries it on PendingCompletion
        // and CompletionBatch persists it in the completion transaction. This was missed initially (only the
        // single-worker path was wired) and surfaced in the demo (UseDispatcher = true → zero issues).
        var scopeFactory = CreateScopeFactory();
        var batch = new CompletionBatch(scopeFactory, _time, NullLogger.Instance, NoDeadlocks, batchSize: 1, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, CompleteJobs);

        var job = await InsertProcessingJob();
        var owner = OwnerOf(job);
        job.CurrentState = State.Failed;
        job.CurrentWorkerId = null;
        job.LastKeepAlive = null;

        var occurrence = ErrorOccurrenceFactory.FromException(
            ErrorSource.Job,
            new InvalidOperationException("boom on order 42"),
            "TestRequest",
            job.TraceId,
            application: null,
            _time.GetUtcNow().UtcDateTime);

        batch.Add(new PendingCompletion(job, owner, [], [], occurrence));

        await batch.FlushAsync();
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());

        var ctx = _fixture.CreateContext();
        var persisted = (await ctx.Set<ErrorOccurrence>().AsNoTracking().ToListAsync(Xunit.TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
        persisted.Source.ShouldBe(ErrorSource.Job);
        persisted.ExceptionType.ShouldBe("System.InvalidOperationException");
        persisted.Culprit.ShouldBe("TestRequest");
        batch.Count.ShouldBe(0);
    }

    [TimedFact]
    public async Task FlushAsync_NothingToSaveButTheCompletions_WritesThemWithoutATransaction()
    {
        // The completion is atomic by itself, so a batch with nothing else to save opens no transaction:
        // on PostgreSQL that is a BEGIN and a COMMIT saved per flush, most of a lightly loaded worker's
        // statements per job.
        var openTransactions = new List<bool>();
        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, Recording(openTransactions));
        var job = await InsertProcessingJob();
        batch.Add(MakeEntry(job));

        await batch.FlushAsync();

        openTransactions.ShouldBe([false]);
        var row = await _fixture.CreateContext().Set<Job>().AsNoTracking().SingleAsync(x => x.Id == job.Id, Xunit.TestContext.Current.CancellationToken);
        row.CurrentState.ShouldBe(State.Completed);
    }

    [TimedFact]
    public async Task FlushAsync_AnErrorOccurrenceInTheBatch_WritesTheCompletionInTheTransactionThatSavesIt()
    {
        // The occurrence row is saved by EF after the completion statement; the two commit together.
        var openTransactions = new List<bool>();
        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, Recording(openTransactions));
        var job = await InsertProcessingJob();
        var owner = OwnerOf(job);
        job.CurrentState = State.Failed;
        job.CurrentWorkerId = null;
        job.LastKeepAlive = null;
        var occurrence = ErrorOccurrenceFactory.FromException(
            ErrorSource.Job,
            new InvalidOperationException("boom"),
            "TestRequest",
            job.TraceId,
            application: null,
            _time.GetUtcNow().UtcDateTime);
        batch.Add(new PendingCompletion(job, owner, [], [], occurrence));

        await batch.FlushAsync();

        openTransactions.ShouldBe([true]);
        (await _fixture.CreateContext().Set<ErrorOccurrence>().CountAsync(Xunit.TestContext.Current.CancellationToken)).ShouldBe(1);
    }

    // A custom provider that does not know the cancel mode refuses a failed job on a marked row. The refused
    // write's transaction has saved the occurrence by then: the job is written again without it.
    [TimedFact]
    public async Task FlushAsync_RefusedFailureThatKeepsItsOutcome_IsWrittenAgainWithoutASecondErrorOccurrence()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var job = await InsertProcessingJob();
        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == job.Id)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.CancellationMode, CancellationMode.GracefulFail), ct);
        var writes = 0;
        var batch = new CompletionBatch(
            CreateScopeFactory(),
            _time,
            NullLogger.Instance,
            NoDeadlocks,
            batchSize: 10,
            flushInterval: TimeSpan.FromSeconds(10),
            _counterBuffer,
            (context, jobs, owners, logs, token) => ++writes == 1
                ? Task.FromResult<IReadOnlyCollection<Guid>>([])
                : CompleteJobs(context, jobs, owners, logs, token));
        var occurrence = ErrorOccurrenceFactory.FromException(
            ErrorSource.Job,
            new InvalidOperationException("boom"),
            "TestRequest",
            job.TraceId,
            application: null,
            _time.GetUtcNow().UtcDateTime);
        var entry = MakeRetriedEntry(job) with { Occurrence = occurrence };
        job.CurrentState = State.Failed;
        batch.Add(entry);

        await batch.FlushAsync();

        writes.ShouldBe(2);
        await using var context = _fixture.CreateContext();
        (await context.Set<ErrorOccurrence>().CountAsync(ct)).ShouldBe(1);
        (await context.Set<Job>().Where(x => x.Id == job.Id).Select(x => x.CurrentState).SingleAsync(ct)).ShouldBe(State.Failed);
    }

    // The provider's statement, noting whether the flush had a transaction open when it ran.
    private static CompletionBatch.CompleteJobs Recording(List<bool> openTransactions) =>
        (context, jobs, owners, logs, ct) =>
        {
            openTransactions.Add(context.Database.CurrentTransaction is not null);

            return CompleteJobs(context, jobs, owners, logs, ct);
        };

    [TimedFact]
    public async Task FlushAsync_WhenEmpty_IsNoOp()
    {
        // Arrange
        var scopeFactory = CreateScopeFactory();
        var batch = new CompletionBatch(scopeFactory, _time, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(1), _counterBuffer, CompleteJobs);

        // Act
        await batch.FlushAsync();
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());

        // Assert
        var ctx = _fixture.CreateContext();
        (await ctx.Set<Counter>().CountAsync(Xunit.TestContext.Current.CancellationToken)).ShouldBe(0);
        (await ctx.Set<JobLog>().CountAsync(Xunit.TestContext.Current.CancellationToken)).ShouldBe(0);
        batch.Count.ShouldBe(0);
    }

    [TimedFact]
    public async Task FlushAsync_WhenCalledTwice_SecondIsNoOp()
    {
        // Arrange
        var scopeFactory = CreateScopeFactory();
        var batch = new CompletionBatch(scopeFactory, _time, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, CompleteJobs);

        var job = await InsertProcessingJob();
        batch.Add(MakeEntry(job));

        // Act
        await batch.FlushAsync();
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());
        var countersAfterFirst = await _fixture.CreateContext().Set<Counter>().CountAsync(Xunit.TestContext.Current.CancellationToken);

        await batch.FlushAsync();
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());

        // Assert
        var countersAfterSecond = await _fixture.CreateContext().Set<Counter>().CountAsync(Xunit.TestContext.Current.CancellationToken);
        countersAfterSecond.ShouldBe(countersAfterFirst);
        batch.Count.ShouldBe(0);
    }

    [TimedFact]
    public async Task IsTimeElapsed_OnlyReturnsTrueAfterInterval()
    {
        // Arrange
        var scopeFactory = CreateScopeFactory();
        var flushInterval = TimeSpan.FromMilliseconds(100);
        var batch = new CompletionBatch(scopeFactory, _time, NullLogger.Instance, NoDeadlocks, batchSize: 100, flushInterval: flushInterval, _counterBuffer, CompleteJobs);

        // Assert empty — no timestamp yet
        batch.IsTimeElapsed.ShouldBeFalse();

        var job = await InsertProcessingJob();
        batch.Add(MakeEntry(job));

        // Just after add — not elapsed
        batch.IsTimeElapsed.ShouldBeFalse();

        // Advance time past interval
        _time.Advance(flushInterval + TimeSpan.FromMilliseconds(1));
        batch.IsTimeElapsed.ShouldBeTrue();

        // Act — flush resets the timestamp
        await batch.FlushAsync();
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());

        // Assert — empty buffer, no timestamp
        batch.IsTimeElapsed.ShouldBeFalse();
    }

    [TimedFact]
    public async Task FlushAsync_WithPoisonEntry_DropsPoisonAndCommitsGoodEntries()
    {
        // Arrange — one real job and one whose row does not exist (deleted while it ran). The statement
        // skips the missing one with its log rows, the good one commits, and the missing one counts
        // nothing.
        var scopeFactory = CreateScopeFactory();
        var batch = new CompletionBatch(scopeFactory, _time, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, CompleteJobs);

        var realJob = await InsertProcessingJob();
        batch.Add(MakeEntry(realJob));

        var phantomJob = new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            Type = "test",
            Message = "{}",
            CreateTime = _time.GetUtcNow().UtcDateTime,
            ScheduleTime = _time.GetUtcNow().UtcDateTime,
            Queue = "default",
        };
        batch.Add(new PendingCompletion(
            phantomJob,
            OwnerOf(phantomJob),
            [new Counter { Key = "stats:succeeded", Value = 1 }],
            [new JobLog { JobId = phantomJob.Id, EventType = "Completed", Timestamp = DateTime.UtcNow, Level = "Information", Message = "phantom" }]));

        // Act
        await batch.FlushAsync();
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());

        // Assert — real job committed, phantom dropped, buffer drained.
        var ctx = _fixture.CreateContext();
        var persisted = await ctx.Set<Job>().FirstAsync(x => x.Id == realJob.Id, Xunit.TestContext.Current.CancellationToken);
        persisted.CurrentState.ShouldBe(State.Completed);
        persisted.CurrentWorkerId.ShouldBeNull();

        (await ctx.Set<Job>().AnyAsync(x => x.Id == phantomJob.Id, Xunit.TestContext.Current.CancellationToken)).ShouldBeFalse();

        // The summed VALUE, not the row count: the buffer collapses a key to one row per flush, so
        // a phantom increment that got through would still be one row, with a value of 2.
        var succeeded = await ctx.Set<Counter>()
            .Where(x => x.Key == "stats:succeeded")
            .SumAsync(x => x.Value, Xunit.TestContext.Current.CancellationToken);
        succeeded.ShouldBe(1);

        (await ctx.Set<JobLog>().AnyAsync(x => x.JobId == phantomJob.Id, Xunit.TestContext.Current.CancellationToken)).ShouldBeFalse();

        batch.Count.ShouldBe(0);
    }

    // A completion the database refuses for a reason that will repeat is not left Processing: StaleJobRecovery would
    // requeue it, the job would run again and its write fail again, without end. It is written Failed, as the single
    // worker's failure arm ends it, and its neighbours complete. The Failed row names the failure's exception type
    // only, never its message.
    [TimedFact]
    public async Task FlushAsync_ACompletionTheDatabaseRefusesForGood_IsWrittenFailedAndIsNotRecovered()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var refused = await InsertProcessingJob();
        var before = await InsertProcessingJob();
        var after = await InsertProcessingJob();
        Task<IReadOnlyCollection<Guid>> Refusing(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken token) =>
            jobs.Any(x => x.Id == refused.Id && x.CurrentState == State.Completed)
                ? throw new DbUpdateException("Injected: the database refused the value 'secret' in this job's completion")
                : CompleteJobs(context, jobs, owners, logs, token);

        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromMinutes(5), _counterBuffer, Refusing);
        batch.Add(MakeEntry(before));
        batch.Add(MakeEntry(refused));
        batch.Add(MakeEntry(after));

        // Act
        await batch.FlushAsync();

        // Assert: recovery, long past the claim's keep-alive, finds nothing to take back.
        var recovered = await TestTasks
            .CreateStaleJobRecovery(_fixture.CreateContext(), TimeProvider.System, TimeSpan.FromMinutes(5))
            .RecoverStaleJobsAsync(ct);
        recovered.Total.ShouldBe(0);

        await using var context = _fixture.CreateContext();
        var jobs = await context.Set<Job>()
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Id, ct);
        jobs[before.Id].CurrentState.ShouldBe(State.Completed);
        jobs[after.Id].CurrentState.ShouldBe(State.Completed);
        jobs[refused.Id].CurrentState.ShouldBe(State.Failed);
        jobs[refused.Id].ExpireAt.ShouldBeNull("a failed job never expires (rule 8.2)");
        jobs[refused.Id].RunId.ShouldBeNull();
        jobs[refused.Id].CurrentWorkerId.ShouldBeNull();

        var logs = await context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == refused.Id)
            .ToListAsync(ct);
        logs.Select(x => x.EventType).ShouldBe(["Failed"]);
        logs[0].Message.ShouldContain(nameof(DbUpdateException));
        logs[0].Message.ShouldNotContain("secret");
        logs[0].Exception.ShouldBeNull();

        var counted = _counterBuffer.Drain().ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        counted["stats:succeeded"].ShouldBe(2);
        counted["stats:failed"].ShouldBe(1);
    }

    [TimedFact]
    public async Task FlushAsync_WithSinglePoisonInLargerBatch_CommitsAllGoodEntries()
    {
        // Arrange — four good jobs and one poison in the middle. Split-on-failure must isolate
        // the single bad entry (via recursive halving) without dropping the neighbours.
        var poisonId = Guid.NewGuid();
        var scopeFactory = CreateScopeFactory();
        var batch = new CompletionBatch(scopeFactory, _time, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, FailingOn(poisonId));

        var good1 = await InsertProcessingJob();
        var good2 = await InsertProcessingJob();
        var good3 = await InsertProcessingJob();
        var good4 = await InsertProcessingJob();

        batch.Add(MakeEntry(good1));
        batch.Add(MakeEntry(good2));

        var phantom = new Job
        {
            Id = poisonId,
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            Type = "test",
            Message = "{}",
            CreateTime = _time.GetUtcNow().UtcDateTime,
            ScheduleTime = _time.GetUtcNow().UtcDateTime,
            Queue = "default",
        };
        batch.Add(new PendingCompletion(phantom, OwnerOf(phantom), [], []));

        batch.Add(MakeEntry(good3));
        batch.Add(MakeEntry(good4));

        // Act
        await batch.FlushAsync();
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());

        // Assert — all four real jobs commit as Completed; phantom is gone.
        var ctx = _fixture.CreateContext();
        var committed = await ctx.Set<Job>()
            .Where(x => x.Id == good1.Id || x.Id == good2.Id || x.Id == good3.Id || x.Id == good4.Id)
            .CountAsync(x => x.CurrentState == State.Completed, Xunit.TestContext.Current.CancellationToken);
        committed.ShouldBe(4);

        (await ctx.Set<Job>().AnyAsync(x => x.Id == phantom.Id, Xunit.TestContext.Current.CancellationToken)).ShouldBeFalse();

        batch.Count.ShouldBe(0);
    }

    [TimedFact]
    public async Task FlushAsync_TransientDbExceptionOnTheFirstAttempt_CompletesEveryJob()
    {
        // Arrange: a command timeout or a dropped connection on the raw completion statement is a transient
        // DbException, not a DbUpdateException. It escaped the batch, which abandoned every drained job.
        var attempts = 0;
        Task<IReadOnlyCollection<Guid>> FailOnce(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct) =>
            Interlocked.Increment(ref attempts) == 1
                ? throw new TransientDbException()
                : CompleteJobs(context, jobs, owners, logs, ct);
        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, FailOnce);
        var first = await InsertProcessingJob();
        var second = await InsertProcessingJob();
        batch.Add(MakeEntry(first));
        batch.Add(MakeEntry(second));

        // Act
        await batch.FlushAsync();
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());

        // Assert
        var ctx = _fixture.CreateContext();
        (await ctx.Set<Job>()
            .Where(x => x.Id == first.Id || x.Id == second.Id)
            .CountAsync(x => x.CurrentState == State.Completed, Xunit.TestContext.Current.CancellationToken))
            .ShouldBe(2);
        (await ctx.Set<Counter>().SumAsync(x => x.Value, Xunit.TestContext.Current.CancellationToken)).ShouldBe(4);
    }

    private sealed class TransientDbException : System.Data.Common.DbException
    {
        public TransientDbException()
            : base("Injected transient failure: the command timed out")
        {
        }

        public TransientDbException(string message)
            : base(message)
        {
        }

        public TransientDbException(string message, Exception innerException)
            : base(message, innerException)
        {
        }

        public TransientDbException(string message, int errorCode)
            : base(message, errorCode)
        {
        }

        public override bool IsTransient => true;
    }

    [TimedFact]
    public async Task FlushAsync_TransientFailurePastTheLease_LeavesTheBatchForRecoveryWithoutSplitting()
    {
        // Arrange: the database stays unreachable, and the completions' leases give no time past the first three
        // retries. Halves of the statement would fail the same way, each after retries of its own.
        var statements = 0;
        Task<IReadOnlyCollection<Guid>> Unreachable(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct)
        {
            Interlocked.Increment(ref statements);

            throw new TransientDbException();
        }

        var clock = new BackoffClock(_time.GetUtcNow());
        var batch = new CompletionBatch(CreateScopeFactory(), clock, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, Unreachable);
        var first = await InsertProcessingJob();
        var second = await InsertProcessingJob();
        batch.Add(MakeEntry(first));
        batch.Add(MakeEntry(second));

        // Act
        await batch.FlushAsync();

        // Assert: the first statement and its three retries, no split; both jobs are still the claim's.
        statements.ShouldBe(4);
        var ctx = _fixture.CreateContext();
        (await ctx.Set<Job>()
            .Where(x => x.Id == first.Id || x.Id == second.Id)
            .CountAsync(x => x.CurrentState == State.Processing && x.RunId == null, Xunit.TestContext.Current.CancellationToken))
            .ShouldBe(2);
        batch.Count.ShouldBe(0);
    }

    // The flush's COMMIT reached the database and its reply was lost: the jobs are written and the error occurrence is
    // saved. The retry's statement finds no row still the run's and writes nothing, but EF inserts the occurrence again
    // and the database refuses its key. That is the refused retry (rule 6.13), discarded: not split, not written as
    // Failed, no Error, nothing counted twice (as the single worker, rule 8.33 lockstep).
    [TimedFact]
    public async Task FlushAsync_CommitReachedTheDatabaseAndItsReplyWasLost_DiscardsTheRetryWithoutAnError()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var failed = await InsertProcessingJob();
        var completed = await InsertProcessingJob();
        var owner = OwnerOf(failed);
        failed.CurrentState = State.Failed;
        failed.CurrentWorkerId = null;
        failed.LastKeepAlive = null;
        var occurrence = ErrorOccurrenceFactory.FromException(
            ErrorSource.Job,
            new InvalidOperationException("boom"),
            "TestRequest",
            failed.TraceId,
            application: null,
            _time.GetUtcNow().UtcDateTime);
        var failedLog = new JobLog { JobId = failed.Id, EventType = "Failed", Timestamp = DateTime.UtcNow, Level = "Error", Message = "Boom" };

        // The first attempt runs the statement, saves the occurrence (as the flush does once the statement wrote the job)
        // and commits the flush's own transaction, then reports the lost reply.
        var statements = 0;
        async Task<IReadOnlyCollection<Guid>> ReplyLostOnce(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken token)
        {
            var written = await CompleteJobs(context, jobs, owners, logs, token);
            if (Interlocked.Increment(ref statements) > 1)
            {
                return written;
            }

            written.ShouldContain(failed.Id);
            context.Set<ErrorOccurrence>().Add(occurrence);
            await context.SaveChangesAsync(token);
            await context.Database.CommitTransactionAsync(token);

            throw new TransientDbException("Injected: the reply to the COMMIT was lost");
        }

        var logger = new CapturingLoggerProvider();
        var classifier = TestTasks.ClassifierFor(_fixture.CreateContext());
        var batch = new CompletionBatch(CreateScopeFactory(), new BackoffClock(_time.GetUtcNow()), logger.CreateLogger("batch"), classifier, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, ReplyLostOnce);
        batch.Add(new PendingCompletion(failed, owner, [new Counter { Key = "stats:failed", Value = 1 }], [failedLog], occurrence));
        batch.Add(MakeEntry(completed));

        await batch.FlushAsync();

        statements.ShouldBe(2, "the first attempt and one retry, not split");
        logger.Logs.Where(x => x.Level >= LogLevel.Error).Select(x => x.Message).ShouldBeEmpty();
        _counterBuffer.Drain().ShouldBeEmpty("the attempt that committed is not counted, as in single-worker mode");

        await using var ctx = _fixture.CreateContext();
        var states = await ctx.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == failed.Id || x.Id == completed.Id)
            .ToDictionaryAsync(x => x.Id, x => x.CurrentState, ct);
        states[failed.Id].ShouldBe(State.Failed);
        states[completed.Id].ShouldBe(State.Completed);
        (await ctx.Set<ErrorOccurrence>().CountAsync(ct)).ShouldBe(1);
        (await ctx.Set<JobLog>().Where(x => x.JobId == failed.Id).Select(x => x.EventType).ToListAsync(ct)).ShouldBe(["Failed"]);
    }

    // The same lost reply for a batch's child: the retried statement writes nothing, and the flush still names the
    // child's parent and the child itself for the finalized wake, as it does for every job it flushed (written or not).
    // Pins the dispatcher half of the lockstep with the single worker, which sends the wake for a refused retry
    // (TransientFinalizingWriteTests.GetAndProcessJob_*ReplyLost_Still*).
    [TimedFact]
    public async Task FlushAsync_CommitReplyLostForABatchChild_StillNamesItsParentForTheWake()
    {
        var child = await InsertProcessingJob();
        var parentId = Guid.NewGuid();
        var entry = MakeEntry(child);
        child.ParentJobId = parentId;

        var statements = 0;
        async Task<IReadOnlyCollection<Guid>> ReplyLostOnce(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken token)
        {
            var written = await CompleteJobs(context, jobs, owners, logs, token);
            if (Interlocked.Increment(ref statements) > 1)
            {
                written.ShouldBeEmpty("the earlier attempt committed");

                return written;
            }

            // No occurrence, so no transaction of the flush's own: the statement committed by itself.
            throw new TransientDbException("Injected: the reply to the statement was lost");
        }

        var batch = new CompletionBatch(CreateScopeFactory(), new BackoffClock(_time.GetUtcNow()), NullLogger.Instance, TestTasks.ClassifierFor(_fixture.CreateContext()), batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, ReplyLostOnce);
        batch.Add(entry);

        var flushed = await batch.FlushAsync();

        statements.ShouldBe(2);
        flushed.Parents.ShouldBe([parentId]);
        flushed.Settled.ShouldBe([child.Id]);
        _counterBuffer.Drain().ShouldBeEmpty();
    }

    // The same lost reply, and ErrorGroupAggregator drains the inbox before the retry: the occurrence the first attempt
    // committed is folded into its group and deleted. The retry's statement writes nothing, so it saves nothing either:
    // the error is not counted a second time.
    [TimedFact]
    public async Task FlushAsync_CommitReplyLostAndTheInboxDrainedBeforeTheRetry_DoesNotSaveTheOccurrenceAgain()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var failed = await InsertProcessingJob();
        var owner = OwnerOf(failed);
        failed.CurrentState = State.Failed;
        failed.CurrentWorkerId = null;
        failed.LastKeepAlive = null;
        var failedLog = new JobLog { JobId = failed.Id, EventType = "Failed", Timestamp = DateTime.UtcNow, Level = "Error", Message = "Boom" };
        var occurrence = OccurrenceOf(failed);

        var statements = 0;
        async Task<IReadOnlyCollection<Guid>> ReplyLostThenDrained(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken token)
        {
            var written = await CompleteJobs(context, jobs, owners, logs, token);
            if (Interlocked.Increment(ref statements) > 1)
            {
                return written;
            }

            // As the flush saves it once the statement wrote the job, then commits: the reply is lost after.
            written.ShouldContain(failed.Id);
            context.Set<ErrorOccurrence>().Add(occurrence);
            await context.SaveChangesAsync(token);
            await context.Database.CommitTransactionAsync(token);
            await using (var aggregator = _fixture.CreateContext())
            {
                (await aggregator.Set<ErrorOccurrence>().ExecuteDeleteAsync(token)).ShouldBe(1);
            }

            throw new TransientDbException("Injected: the reply to the COMMIT was lost");
        }

        var logger = new CapturingLoggerProvider();
        var batch = new CompletionBatch(CreateScopeFactory(), new BackoffClock(_time.GetUtcNow()), logger.CreateLogger("batch"), TestTasks.ClassifierFor(_fixture.CreateContext()), batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, ReplyLostThenDrained);
        batch.Add(new PendingCompletion(failed, owner, [new Counter { Key = "stats:failed", Value = 1 }], [failedLog], occurrence));

        await batch.FlushAsync();

        statements.ShouldBe(2);
        logger.Logs.Where(x => x.Level >= LogLevel.Error).Select(x => x.Message).ShouldBeEmpty();
        _counterBuffer.Drain().ShouldBeEmpty();
        await using var ctx = _fixture.CreateContext();
        (await ctx.Set<ErrorOccurrence>().CountAsync(ct)).ShouldBe(0, "folded once by the aggregator, not saved again by the retry");
        (await ctx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == failed.Id, ct)).CurrentState.ShouldBe(State.Failed);
    }

    // A failed attempt with a retry to come, whose job was deleted while it ran, beside a completed job. The flush's
    // statement writes the completed job and refuses the other; the COMMIT goes through and its reply is lost. The retry's
    // statement writes nothing: the refused job still goes through the resend, which ends it Deleted as the request asks
    // (rule 8.5), with its error occurrence saved once, as the single worker saves it.
    [TimedFact]
    public async Task FlushAsync_CommitReplyLostBesideAJobRefusedForItsCancellation_StillEndsThatJobAsItsRequestAsks()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var completed = await InsertProcessingJob();
        var retried = await InsertProcessingJob();
        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == retried.Id)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.CancellationMode, CancellationMode.Graceful), ct);

        var statements = 0;
        async Task<IReadOnlyCollection<Guid>> ReplyLostOnce(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken token)
        {
            var written = await CompleteJobs(context, jobs, owners, logs, token);
            if (Interlocked.Increment(ref statements) > 1)
            {
                return written;
            }

            await context.SaveChangesAsync(token);
            await context.Database.CommitTransactionAsync(token);

            throw new TransientDbException("Injected: the reply to the COMMIT was lost");
        }

        var logger = new CapturingLoggerProvider();
        var batch = new CompletionBatch(CreateScopeFactory(), new BackoffClock(_time.GetUtcNow()), logger.CreateLogger("batch"), TestTasks.ClassifierFor(_fixture.CreateContext()), batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, ReplyLostOnce);
        batch.Add(MakeEntry(completed));
        batch.Add(MakeRetriedEntry(retried) with { Occurrence = OccurrenceOf(retried) });

        await batch.FlushAsync();

        logger.Logs.Where(x => x.Level >= LogLevel.Error).Select(x => x.Message).ShouldBeEmpty();
        await using var ctx = _fixture.CreateContext();
        var states = await ctx.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == retried.Id || x.Id == completed.Id)
            .ToDictionaryAsync(x => x.Id, x => x.CurrentState, ct);
        states[completed.Id].ShouldBe(State.Completed);
        states[retried.Id].ShouldBe(State.Deleted, "the resend runs after the refused retry");
        (await ctx.Set<ErrorOccurrence>().CountAsync(ct)).ShouldBe(1);
    }

    // A failed attempt whose row was taken over while it ran (another run id): the statement refuses its completion,
    // and its error occurrence is not saved beside the refused write (rule 8.5: the run that holds the row records it).
    [TimedFact]
    public async Task FlushAsync_AFailedAttemptWhoseRowIsAnotherRunsNow_SavesNoErrorOccurrence()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var failed = await InsertProcessingJob();
        var owner = OwnerOf(failed);
        await _fixture.CreateContext().Set<Job>()
            .Where(x => x.Id == failed.Id)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.RunId, Guid.NewGuid()), ct);
        failed.CurrentState = State.Failed;
        failed.CurrentWorkerId = null;
        failed.LastKeepAlive = null;
        var failedLog = new JobLog { JobId = failed.Id, EventType = "Failed", Timestamp = DateTime.UtcNow, Level = "Error", Message = "Boom" };

        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, CompleteJobs);
        batch.Add(new PendingCompletion(failed, owner, [new Counter { Key = "stats:failed", Value = 1 }], [failedLog], OccurrenceOf(failed)));

        await batch.FlushAsync();

        _counterBuffer.Drain().ShouldBeEmpty();
        await using var ctx = _fixture.CreateContext();
        (await ctx.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == failed.Id, ct)).CurrentState.ShouldBe(State.Processing);
        (await ctx.Set<ErrorOccurrence>().CountAsync(ct)).ShouldBe(0);
    }

    [TimedFact]
    public async Task FlushAsync_TransientFailuresWhileTheLeaseHolds_KeepsRetryingAndWritesTheJobs()
    {
        // Arrange: six failures, more than the three retries every write gets; the lease lasts a minute.
        var clock = new BackoffClock(_time.GetUtcNow());
        var statements = 0;
        Task<IReadOnlyCollection<Guid>> FailSixTimes(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct) =>
            Interlocked.Increment(ref statements) <= 6
                ? throw new TransientDbException()
                : CompleteJobs(context, jobs, owners, logs, ct);
        var batch = new CompletionBatch(CreateScopeFactory(), clock, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, FailSixTimes);
        var job = await InsertProcessingJob();
        batch.Add(MakeEntry(job) with { RetryUntil = clock.GetUtcNow().UtcDateTime.AddMinutes(1) });

        // Act
        await batch.FlushAsync();

        // Assert
        statements.ShouldBe(7);
        var ctx = _fixture.CreateContext();
        (await ctx.Set<Job>().SingleAsync(x => x.Id == job.Id, Xunit.TestContext.Current.CancellationToken))
            .CurrentState.ShouldBe(State.Completed);
    }

    [TimedFact]
    public async Task FlushAsync_TransientFailuresUntilTheLeaseEnds_StopsRetryingAtTheLease()
    {
        // Arrange: the lease ends one second from now. Retries wait 50, 100, 200 (the three always made), 400 and
        // 800 ms on the clock: the write at 750 ms is still inside the lease, the one at 1,550 ms is not retried.
        var clock = new BackoffClock(_time.GetUtcNow());
        var statements = 0;
        Task<IReadOnlyCollection<Guid>> Unreachable(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct)
        {
            Interlocked.Increment(ref statements);

            throw new TransientDbException();
        }

        var batch = new CompletionBatch(CreateScopeFactory(), clock, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, Unreachable);
        var job = await InsertProcessingJob();
        batch.Add(MakeEntry(job) with { RetryUntil = clock.GetUtcNow().UtcDateTime.AddSeconds(1) });

        // Act
        await batch.FlushAsync();

        // Assert
        statements.ShouldBe(6);
        var ctx = _fixture.CreateContext();
        (await ctx.Set<Job>().SingleAsync(x => x.Id == job.Id, Xunit.TestContext.Current.CancellationToken))
            .CurrentState.ShouldBe(State.Processing);
    }

    [TimedFact]
    public async Task FlushAsync_HostStoppingDuringAnOutage_StopsRetryingAfterTheStopBudget()
    {
        // Arrange: the lease lasts an hour, but the host is stopping. Past the three retries every write gets (350 ms
        // of backoff), retries wait 400, 800, 1,600 and 2,000 ms: the write at 3,150 ms is inside the 5 s stop budget,
        // the one at 5,150 ms is not retried.
        var clock = new BackoffClock(_time.GetUtcNow());
        var statements = 0;
        Task<IReadOnlyCollection<Guid>> Unreachable(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct)
        {
            Interlocked.Increment(ref statements);

            throw new TransientDbException();
        }

        var batch = new CompletionBatch(CreateScopeFactory(), clock, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, Unreachable);
        var job = await InsertProcessingJob();
        batch.Add(MakeEntry(job) with { RetryUntil = clock.GetUtcNow().UtcDateTime.AddHours(1) });
        batch.Stopping();

        // Act
        await batch.FlushAsync();

        // Assert
        statements.ShouldBe(8);
        var ctx = _fixture.CreateContext();
        (await ctx.Set<Job>().SingleAsync(x => x.Id == job.Id, Xunit.TestContext.Current.CancellationToken))
            .CurrentState.ShouldBe(State.Processing);
    }

    [TimedFact]
    public async Task FlushAsync_HostStoppingWhileTheDatabaseClockStepsBack_StillStopsAfterTheStopBudget()
    {
        // Arrange: as above, but the database clock is corrected back by an hour after the three retries. The stop
        // budget is the time that passed since the stop, which the correction does not change: still 8 statements.
        var clock = new BackoffClock(_time.GetUtcNow());
        var statements = 0;
        Task<IReadOnlyCollection<Guid>> Unreachable(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct)
        {
            if (Interlocked.Increment(ref statements) == 5)
            {
                clock.StepBack(TimeSpan.FromHours(1));
            }

            throw new TransientDbException();
        }

        var batch = new CompletionBatch(CreateScopeFactory(), clock, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, Unreachable);
        var job = await InsertProcessingJob();
        batch.Add(MakeEntry(job) with { RetryUntil = clock.GetUtcNow().UtcDateTime.AddHours(3) });
        batch.Stopping();

        // Act
        await batch.FlushAsync();

        // Assert
        statements.ShouldBe(8);
    }

    [TimedFact]
    public async Task FlushAsync_ABareTimeoutPastTheLeaseOnTheFirstStatement_StillWritesTheNextStatement()
    {
        // Arrange: one buffer of 1 makes 4 jobs per statement, so 5 jobs are two statements. The first one's jobs meet a
        // timeout that is not a DbException (transient, IsUnreachableByDefault) on every try, and their leases give no
        // time past the three retries.
        var stuck = new HashSet<Guid>();
        Task<IReadOnlyCollection<Guid>> TimesOutForTheFirstFour(DbContext context, IReadOnlyList<Job> jobs, IReadOnlyList<JobRunOwner> owners, IReadOnlyList<JobLog> logs, CancellationToken ct) =>
            jobs.Any(x => stuck.Contains(x.Id))
                ? throw new TimeoutException("Injected: the server did not answer")
                : CompleteJobs(context, jobs, owners, logs, ct);
        var logs = new CapturingLoggerProvider();
        var batch = new CompletionBatch(CreateScopeFactory(), new BackoffClock(_time.GetUtcNow()), logs.CreateLogger("batch"), NoDeadlocks, batchSize: 1, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, TimesOutForTheFirstFour);
        var jobs = new List<Job>();
        for (var i = 0; i < 5; i++)
        {
            jobs.Add(await InsertProcessingJob());
        }

        foreach (var job in jobs.OrderBy(x => x.Id))
        {
            if (stuck.Count < 4)
            {
                stuck.Add(job.Id);
            }

            batch.Add(MakeEntry(job));
        }

        // Act
        await batch.FlushAsync();

        // Assert: the first statement's jobs are left for recovery, the second statement's job is written, and the
        // give-up is the exhausted-retries line, not a poison completion.
        var ctx = _fixture.CreateContext();
        var states = await ctx.Set<Job>()
            .AsNoTracking()
            .Select(x => new { x.Id, x.CurrentState })
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
        states.Where(x => stuck.Contains(x.Id)).ShouldAllBe(x => x.CurrentState == State.Processing);
        states.Where(x => !stuck.Contains(x.Id)).ShouldAllBe(x => x.CurrentState == State.Completed);

        // Both lines are matched by the fault suite (CutCompletionScenario): keep their beginnings.
        logs.Logs.Count(x => x.Message.StartsWith("Completion flush hit a transient failure", StringComparison.Ordinal)).ShouldBe(3);
        logs.Logs.ShouldContain(x => x.Message.StartsWith("Could not write the completions of 4 jobs", StringComparison.Ordinal));
        logs.Logs.ShouldNotContain(x => x.Message.Contains("poison", StringComparison.Ordinal));
    }

    [TimedFact]
    public async Task FlushAsync_WhenClassifierStopsReportingTransient_ExitsRetryAndSplitsOnFailure()
    {
        // The classifier is consulted on every throw, not once. When the first throw is
        // reported transient but the next throw is reported non-transient, the retry loop
        // exits immediately and falls through to split-on-failure. Phantom-alone setup so
        // the assertion is "poison dropped, classifier called exactly twice" — no recursive
        // split to distort the call count.
        var classifier = new OnceTransientClassifier();
        var poisonId = Guid.NewGuid();
        var scopeFactory = CreateScopeFactory();
        var batch = new CompletionBatch(scopeFactory, _time, NullLogger.Instance, classifier, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, FailingOn(poisonId));

        var phantomJob = new Job
        {
            Id = poisonId,
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            Type = "test",
            Message = "{}",
            CreateTime = _time.GetUtcNow().UtcDateTime,
            ScheduleTime = _time.GetUtcNow().UtcDateTime,
            Queue = "default",
        };
        batch.Add(new PendingCompletion(phantomJob, OwnerOf(phantomJob), [], []));

        // Act
        await batch.FlushAsync();
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());

        // Assert — first throw reported transient (retry). The second is asked twice, by the retry arm and by the
        // exhausted-transient arm, and is non-transient both times, so it reaches the DbUpdateException catch, where
        // the isolated entry is written Failed (rule 6.13). That write's own throw (FailingOn refuses the job in any
        // state) is asked twice more, after which the poison is dropped.
        classifier.CallCount.ShouldBe(5);

        var ctx = _fixture.CreateContext();
        (await ctx.Set<Job>().AnyAsync(x => x.Id == phantomJob.Id, Xunit.TestContext.Current.CancellationToken))
            .ShouldBeFalse();

        batch.Count.ShouldBe(0);
    }

    [TimedFact]
    public async Task FlushAsync_WhenTheDatabaseIsUnreachable_ThrowsAndLeavesTheRowsProcessing()
    {
        // Not a DbUpdateException, so there is nothing to split or retry: the failure reaches the
        // caller, the buffer is already drained, and the rows stay Processing for StaleJobRecovery.
        // A disposed context stands in for a connection that cannot be opened.
        var job = await InsertProcessingJob();
        var unreachable = _fixture.CreateContext();
        await unreachable.DisposeAsync();

        var services = new ServiceCollection();
        services.AddScoped<IWarpServerContext>(_ => new TestServerContext(unreachable));
        await using var provider = services.BuildServiceProvider();

        var batch = new CompletionBatch(provider.GetRequiredService<IServiceScopeFactory>(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, CompleteJobs);
        batch.Add(MakeEntry(job));

        // Act
        await Should.ThrowAsync<ObjectDisposedException>(batch.FlushAsync);
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());

        // Assert
        batch.Count.ShouldBe(0);

        var ctx = _fixture.CreateContext();
        var persisted = await ctx.Set<Job>().FirstAsync(x => x.Id == job.Id, Xunit.TestContext.Current.CancellationToken);
        persisted.CurrentState.ShouldBe(State.Processing);

        // Nothing committed, so nothing was counted.
        (await ctx.Set<Counter>().AnyAsync(Xunit.TestContext.Current.CancellationToken)).ShouldBeFalse();
    }

    [TimedFact]
    public async Task Add_WhileAnotherThreadDrains_NoCompletionIsLostOrSeenTwice()
    {
        // The shutdown flush (WarpDispatcherWorker.StopAsync) can run on the host's thread while the
        // worker loop is still adding. The interleaving that loses an entry sits between two statements
        // inside the drain, where no handler can be pinned, so this one test does what the rest of the
        // suite avoids: it runs the two callers against each other many times and counts. Every added
        // completion must come out of exactly one drain. Without the lock it loses entries or throws.
        const int total = 200_000;
        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, CompleteJobs);
        var entries = Enumerable.Range(0, total)
            .Select(_ => Phantom())
            .ToArray();

        var drained = new List<PendingCompletion>(total);
        var adding = Task.Run(
            () =>
            {
                foreach (var entry in entries)
                {
                    batch.Add(entry);
                }
            },
            Xunit.TestContext.Current.CancellationToken);

        while (!adding.IsCompleted)
        {
            drained.AddRange(batch.Drain());
        }

        await adding;
        drained.AddRange(batch.Drain());

        drained.Count.ShouldBe(total);
        drained.Select(x => x.Job.Id).Distinct().Count().ShouldBe(total);
        batch.Count.ShouldBe(0);
    }

    [TimedFact]
    public void Holds_ABufferDrainedEarlyWhileANewOneWaits_OnlyTheNewOne()
    {
        // The flush timer started for a buffer must not flush the next one. Under load a buffer is
        // usually drained early (full, or the group idle) and the next starts at once, so its
        // predecessor's timer fired into a buffer a moment old: flushes ran twice as often with half
        // as many jobs, and throughput fell 9-20% on the CI benchmark.
        var batch = new CompletionBatch(CreateScopeFactory(), _time, NullLogger.Instance, NoDeadlocks, batchSize: 10, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, CompleteJobs);
        batch.Add(Phantom(), out var first);
        batch.Drain();
        batch.Add(Phantom(), out var second);

        // Act
        var holdsFirst = batch.Holds(first);
        var holdsSecond = batch.Holds(second);

        // Assert
        holdsFirst.ShouldBeFalse();
        holdsSecond.ShouldBeTrue();
    }

    // FlushAsync takes no CancellationToken on purpose (PR #127): a caller that could cancel a drained
    // flush mid-commit lost the drained entries and left their jobs Processing for StaleJobRecovery.
    // The signature is the guard; a test that calls it and checks the commit was a copy of
    // FlushAsync_PersistsAllBufferedCompletions_WhenSizeReached.
    [TimedFact]
    public async Task Add_WhenBatchSizeIsOne_MarksFullImmediately()
    {
        // Arrange
        var scopeFactory = CreateScopeFactory();
        var batch = new CompletionBatch(scopeFactory, _time, NullLogger.Instance, NoDeadlocks, batchSize: 1, flushInterval: TimeSpan.FromSeconds(10), _counterBuffer, CompleteJobs);

        var job = await InsertProcessingJob();

        // Act
        batch.Add(MakeEntry(job));

        // Assert
        batch.IsFull.ShouldBeTrue();
        batch.Count.ShouldBe(1);

        // Flush commits the single entry
        await batch.FlushAsync();
        await TestTasks.FlushCountersAsync(_counterBuffer, _fixture.CreateContext());
        var persisted = await _fixture.CreateContext().Set<Job>().FirstAsync(x => x.Id == job.Id, Xunit.TestContext.Current.CancellationToken);
        persisted.CurrentState.ShouldBe(State.Completed);
    }

    // A fake clock that counts the timers started on it and not yet disposed.
    private sealed class LiveTimerCountingTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int _live;

        public int LiveTimers => Volatile.Read(ref _live);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _live);

            return new CountedTimer(base.CreateTimer(callback, state, dueTime, period), this);
        }

        private sealed class CountedTimer(ITimer inner, LiveTimerCountingTimeProvider owner) : ITimer
        {
            private int _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                Ended();
                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Ended();

                return inner.DisposeAsync();
            }

            private void Ended()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._live);
                }
            }
        }
    }
}

// A clock that only moves when something waits on it: a timer fires at once and moves the clock by its due time. A
// retry's backoff therefore takes no real time, and how far the clock has moved is exactly the backoff waited.
internal sealed class BackoffClock(DateTimeOffset start) : TimeProvider
{
    private readonly Lock _gate = new();
    private DateTimeOffset _now = start;

    // The monotonic clock: moves with every delay, as the time does, but never with StepBack.
    private long _elapsed = 1;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _elapsed;
        }
    }

    // A correction of the database clock: UTC goes back, the time that has passed does not.
    public void StepBack(TimeSpan by)
    {
        lock (_gate)
        {
            _now -= by;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
        {
            lock (_gate)
            {
                _now += dueTime;
                _elapsed += dueTime.Ticks;
            }
        }

        return System.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, period);
    }
}

internal sealed class BatchTestTimeProvider(DateTime start) : TimeProvider
{
    private DateTime _now = DateTime.SpecifyKind(start, DateTimeKind.Utc);

    public override DateTimeOffset GetUtcNow() => new(_now, TimeSpan.Zero);

    public void Advance(TimeSpan delta) => _now = _now.Add(delta);
}
