using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Worker;

// #576: StaleJobRecovery can take a job back while its handler still runs (its keep-alive was missed for longer
// than InvisibilityTimeout), and another claim can take it again. The old run's writes were already refused by the
// run id, but its handler ran on beside the new attempt. Now the group's monitor sees from its keep-alive renewal
// that the row is no longer this run's and cancels the handler's token; the attempt ends without a write, so the
// row, its log and the outcome counters belong to the other run only. Two jobs in one group, one taken over: the
// other one is neither cancelled nor touched. Both worker modes.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class TakenOverHandlerIntegrationTestsBase : IntegrationTestBase
{
    protected TakenOverHandlerIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renewal_JobTakenOverWhileItsHandlerRuns_CancelsOnlyThatHandlerAndWritesNothingForIt(bool useDispatcher)
    {
        // Arrange
        var signal = new TakenOverSignal();
        Guid takenOver;
        Guid other;
        TakenOverRow secondRun;
        await using (var server = await StartAsync(signal, useDispatcher))
        {
            var publisher = server.CreatePublisher();
            takenOver = await publisher.Enqueue(new TakenOverRequest { Label = "taken over" });
            other = await publisher.Enqueue(new TakenOverRequest { Label = "other" });
            await publisher.SaveChangesAsync(Ct);
            try
            {
                await WaitForBothHandlersAsync(signal);

                // Act
                secondRun = await TakeOverAsync(server, takenOver);

                // Assert: the taken-over handler is cancelled, the other is not.
                (await signal.Cancelled.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the taken-over handler was never cancelled");
                signal.CancelledLabels.ShouldBe(["taken over"]);
            }
            finally
            {
                signal.CanFinish.Release(2);
            }

            await server.WaitForJobState(other, State.Completed);
        }

        // The host has stopped: the old attempt has ended and the counter buffer is flushed.
        signal.CancelledLabels.ShouldBe(["taken over"]);
        await AssertBelongsToTheSecondRunAsync(takenOver, secondRun);
    }

    // StaleJobRecovery takes the job back and the SAME group claims it again while the first run's handler still runs:
    // two runs of one job in one group's monitor. The first run's watch is not replaced by the second's: its handler is
    // cancelled as taken over, and the second run is renewed and completes the job, counted once.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renewal_TheGroupClaimsTheJobAgainWhileItsLostRunStillRuns_CancelsTheLostRunAndTheNewOneCompletes(bool useDispatcher)
    {
        // Arrange — from the take-back until the second run is registered, the job's renewals fail (reporting nothing),
        // those already sent included (their results are held too), so the first run is found lost only by a renewal
        // sent for both runs, never by one still holding it alone.
        var signal = new TakenOverSignal();
        var gate = new RenewalGate();
        Guid jobId;
        await using (var server = await StartAsync(signal, useDispatcher, gate.Install))
        {
            try
            {
                var publisher = server.CreatePublisher();
                jobId = await publisher.Enqueue(new TakenOverRequest { Label = "reclaimed" });
                await publisher.SaveChangesAsync(Ct);
                (await signal.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the first run never started");

                // Act
                gate.Close(jobId);
                await TakeBackAsync(server, jobId);
                (await signal.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the group never claimed the job again");
                gate.OpenFor((await server.GetJob(jobId)).RunId.ShouldNotBeNull());

                // Assert: the lost run is cancelled while the second one still runs.
                (await signal.Cancelled.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the lost run's handler was never cancelled");
            }
            finally
            {
                // Two: when the lost run was not cancelled both handlers still wait, and the host must still stop.
                signal.CanFinish.Release(2);
            }

            await server.WaitForJobState(jobId, State.Completed);
        }

        // The host has stopped: both attempts have ended and the counter buffer is flushed.
        signal.CancelledLabels.ShouldBe(["reclaimed"]);
        await using var context = Fixture.CreateContext();
        (await context.Set<Job>().AsNoTracking().Where(x => x.Id == jobId).Select(x => x.CurrentState).SingleAsync(Ct)).ShouldBe(State.Completed);
        (await context.Set<ErrorOccurrence>().AsNoTracking().Where(x => x.JobId == jobId).CountAsync(Ct)).ShouldBe(0);
        var succeeded = await context.Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key == OutcomeStatKeys.Succeeded)
            .SumAsync(x => (long)x.Value, Ct);
        succeeded += await context.Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key == OutcomeStatKeys.Succeeded)
            .SumAsync(x => x.Value, Ct);
        succeeded.ShouldBe(1);
    }

    // A handler that never looks at its token runs to its end; its return then sends nothing for the job, not even a
    // write the run id would refuse.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renewal_JobTakenOverWhileAHandlerThatIgnoresItsTokenRuns_ItsReturnSendsNothing(bool useDispatcher)
    {
        // Arrange
        using var spans = new ActivityListenerHarness();
        var signal = new TakenOverSignal();
        var recorder = new StatementRecorder();
        var mark = -1;
        signal.OnCancelled = () => Volatile.Write(ref mark, recorder.Statements.Count);
        Guid takenOver;
        Guid other;
        TakenOverRow secondRun;
        await using (var server = await StartAsync(signal, useDispatcher, services => services.AddServerContextInterceptor(recorder)))
        {
            var publisher = server.CreatePublisher();
            takenOver = await publisher.Enqueue(new TakenOverRequest { Label = "taken over", ObservesToken = false });
            other = await publisher.Enqueue(new TakenOverRequest { Label = "other" });
            await publisher.SaveChangesAsync(Ct);
            try
            {
                await WaitForBothHandlersAsync(signal);

                // Act
                secondRun = await TakeOverAsync(server, takenOver);

                // Assert: its token is cancelled all the same; it returns once released.
                (await signal.Cancelled.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the taken-over handler's token was never cancelled");
            }
            finally
            {
                signal.CanFinish.Release(2);
            }

            await server.WaitForJobState(other, State.Completed);
        }

        signal.CancelledLabels.ShouldBe(["taken over"]);
        await AssertBelongsToTheSecondRunAsync(takenOver, secondRun);

        var statements = recorder.Statements;
        var at = Volatile.Read(ref mark);
        at.ShouldBeGreaterThan(0);
        statements.Take(at).ShouldContain(x => Names(x, takenOver), "no renewal of the job was recognised");
        statements.Skip(at).Where(x => Names(x, takenOver) && !IsMonitorLogSave(x)).Select(x => x.Sql).ShouldBeEmpty();

        // Ended as taken over on its span too, not as succeeded: the check after the handler returned decided it, in
        // dispatcher mode as well, where the refused completion is a command the recorder cannot see.
        var id = takenOver.ToString();
        bool OfJob(Activity x) => string.Equals(x.GetTagItem(WarpTelemetryAttributes.MessagingMessageId)?.ToString(), id, StringComparison.Ordinal);
        var ended = await spans.WaitForAsync("process default", x => x.Any(OfJob), Ct);
        ended.Where(OfJob).ShouldHaveSingleItem().GetTagItem(WarpTelemetryAttributes.WarpJobStatus).ShouldBe("taken-over");
    }

    // The attempt's end sends nothing for the job: no write, and no read of the row after a refused one. The rows alone
    // cannot show this, since a refused write leaves them as they are; the commands can. Seen through EF's command
    // interceptor: the single worker's finalizing save and, in dispatcher mode, the read of the row that follows a
    // refused completion (the completion statement itself is a bare command on the connection, which EF does not see).
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renewal_JobTakenOverWhileItsHandlerRuns_ItsEndSendsNoCommandForTheJob(bool useDispatcher)
    {
        // Arrange — the mark is taken by the handler as it sees its token cancelled, before the worker ends the attempt.
        var signal = new TakenOverSignal();
        var recorder = new StatementRecorder();
        var mark = -1;
        signal.OnCancelled = () => Volatile.Write(ref mark, recorder.Statements.Count);
        Guid takenOver;
        Guid other;
        await using (var server = await StartAsync(signal, useDispatcher, services => services.AddServerContextInterceptor(recorder)))
        {
            var publisher = server.CreatePublisher();
            takenOver = await publisher.Enqueue(new TakenOverRequest { Label = "taken over" });
            other = await publisher.Enqueue(new TakenOverRequest { Label = "other" });
            await publisher.SaveChangesAsync(Ct);
            try
            {
                await WaitForBothHandlersAsync(signal);

                // Act
                await TakeOverAsync(server, takenOver);
                (await signal.Cancelled.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the taken-over handler was never cancelled");
            }
            finally
            {
                signal.CanFinish.Release(2);
            }

            await server.WaitForJobState(other, State.Completed);
        }

        // Assert — the host has stopped, so the attempt has ended. Before the mark the renewals named the job, so a
        // command for it is recognised in this provider's form.
        var statements = recorder.Statements;
        var at = Volatile.Read(ref mark);
        at.ShouldBeGreaterThan(0);
        statements.Take(at).ShouldContain(x => Names(x, takenOver), "no renewal of the job was recognised");
        statements.Skip(at).Where(x => Names(x, takenOver) && !IsMonitorLogSave(x)).Select(x => x.Sql).ShouldBeEmpty();
    }

    // The host starts stopping after the monitor cancelled the handler and before it throws: the worker's token is then
    // cancelled too, and the attempt must still end without a write (no failure arm, no error occurrence). The host's
    // stop gives up after ShutdownTimeout with the handler still held, by when every worker's token has fired.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renewal_TakenOverAndTheHostStopsBeforeTheHandlerThrows_EndsWithoutAWrite(bool useDispatcher)
    {
        // Arrange
        var signal = new TakenOverSignal();
        var recorder = new StatementRecorder();
        var mark = -1;
        signal.OnCancelled = () => Volatile.Write(ref mark, recorder.Statements.Count);
        var server = await StartAsync(
            signal,
            useDispatcher,
            services =>
            {
                services.AddServerContextInterceptor(recorder);
                services.Configure<HostOptions>(x => x.ShutdownTimeout = TimeSpan.FromMilliseconds(500));
            });
        Guid takenOver;
        TakenOverRow secondRun;
        try
        {
            try
            {
                var publisher = server.CreatePublisher();
                takenOver = await publisher.Enqueue(new TakenOverRequest { Label = "taken over", PinnedAfterCancel = true });
                await publisher.SaveChangesAsync(Ct);
                (await signal.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the handler never started");
                secondRun = await TakeOverAsync(server, takenOver);
                (await signal.Cancelled.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the taken-over handler was never cancelled");
            }
            finally
            {
                // Act: the host stops while the handler is held after its cancel.
                await server.DisposeAsync();
            }
        }
        finally
        {
            signal.CanFinish.Release();
        }

        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the held worker did not finish");

        // Assert
        var statements = recorder.Statements;
        var at = Volatile.Read(ref mark);
        at.ShouldBeGreaterThan(0);
        statements.Take(at).ShouldContain(x => Names(x, takenOver), "no renewal of the job was recognised");
        statements.Skip(at).Where(x => Names(x, takenOver) && !IsMonitorLogSave(x)).Select(x => x.Sql).ShouldBeEmpty();
        await AssertRowAndLogAsync(takenOver, secondRun);
    }

    // The handler has returned and its scope is being disposed when the job is taken over: the job is still watched
    // during the scope's cleanup (renewed, so a slow cleanup does not let recovery take back a job that succeeded), so the
    // takeover is seen and the attempt ends with no write, also when the cleanup then throws (no failure, no occurrence).
    [TimedTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Renewal_JobTakenOverWhileItsHandlerScopeIsDisposed_EndsWithoutAWrite(bool useDispatcher, bool cleanupThrows)
    {
        // Arrange
        using var spans = new ActivityListenerHarness();
        var signal = new ScopeCleanupSignal();
        var recorder = new StatementRecorder();
        var mark = -1;
        signal.OnCancelled = () => Volatile.Write(ref mark, recorder.Statements.Count);
        var server = await StartAsync(
            new TakenOverSignal(),
            useDispatcher,
            services =>
            {
                services.AddServerContextInterceptor(recorder);
                services.AddSingleton(signal);
                services.AddScoped<SlowScopedResource>();
            });
        Guid takenOver;
        TakenOverRow secondRun;
        try
        {
            try
            {
                var publisher = server.CreatePublisher();
                takenOver = await publisher.Enqueue(new SlowCleanupRequest { CleanupThrows = cleanupThrows });
                await publisher.SaveChangesAsync(Ct);
                (await signal.InCleanup.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the handler scope's cleanup never started");

                // Act
                secondRun = await TakeOverAsync(server, takenOver);
                (await signal.Cancelled.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the job was not watched during its scope's cleanup");
            }
            finally
            {
                signal.CanFinishCleanup.Release();
            }
        }
        finally
        {
            await server.DisposeAsync();
        }

        (await server.WaitForWorkToEndAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("the worker did not finish");

        // Assert
        var statements = recorder.Statements;
        var at = Volatile.Read(ref mark);
        at.ShouldBeGreaterThan(0);
        statements.Take(at).ShouldContain(x => Names(x, takenOver), "no renewal of the job was recognised");
        statements.Skip(at).Where(x => Names(x, takenOver) && !IsMonitorLogSave(x)).Select(x => x.Sql).ShouldBeEmpty();
        await AssertRowAndLogAsync(takenOver, secondRun);

        // Ended as taken over on its span too, whether the cleanup returned or threw: not succeeded, not failed.
        var id = takenOver.ToString();
        bool OfJob(Activity x) => string.Equals(x.GetTagItem(WarpTelemetryAttributes.MessagingMessageId)?.ToString(), id, StringComparison.Ordinal);
        var ended = await spans.WaitForAsync("process default", x => x.Any(OfJob), Ct);
        ended.Where(OfJob).ShouldHaveSingleItem().GetTagItem(WarpTelemetryAttributes.WarpJobStatus).ShouldBe("taken-over");
    }

    // A taken-over attempt leaves through the first catch with its handler scope still alive, so the outer finally
    // disposes it. A scoped service that throws from Dispose must not skip the bookkeeping after it: the job's span
    // ends and the active-jobs count goes back down. The exception itself still leaves the job method (logged by the
    // worker's loop).
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renewal_TakenOverAndItsScopeDisposalThrows_StillEndsItsSpanAndActiveCount(bool useDispatcher)
    {
        // Arrange — a queue of its own, so the process-wide active-jobs count read here is this test's alone.
        var queue = $"cleanup-throws-{Guid.NewGuid():N}";
        var active = 0L;
        using var meter = new MeterListener
        {
            InstrumentPublished = (x, y) =>
            {
                if (string.Equals(x.Meter.Name, WarpTelemetry.ServiceName, StringComparison.Ordinal) && string.Equals(x.Name, "warp.job.active", StringComparison.Ordinal))
                {
                    y.EnableMeasurementEvents(x);
                }
            },
        };
        meter.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, "queue", StringComparison.Ordinal) && string.Equals(tag.Value as string, queue, StringComparison.Ordinal))
                {
                    Interlocked.Add(ref active, value);
                }
            }
        });
        meter.Start();
        using var spans = new ActivityListenerHarness();
        var signal = new ScopeCleanupSignal();
        var server = await WarpTestServer.StartAsync(
            Fixture,
            config =>
            {
                // The single-worker half is the point of the false case.
                config.UseDispatcher = useDispatcher;
                config.Queues = [queue];
                config.CancellationCheckInterval = TimeSpan.FromMilliseconds(200);
            },
            services =>
            {
                services.AddSingleton(signal);
                services.AddScoped<ThrowingScopedResource>();
            });
        Guid takenOver;
        await using (server)
        {
            var publisher = server.CreatePublisher();
            takenOver = await publisher.Enqueue(new CleanupThrowsAfterTakeoverRequest(), queue: queue);
            await publisher.SaveChangesAsync(Ct);
            (await signal.Started.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the handler never started");

            // Act
            await TakeOverAsync(server, takenOver);

            // Assert — the span ends, as taken over.
            var id = takenOver.ToString();
            bool OfJob(Activity x) => string.Equals(x.GetTagItem(WarpTelemetryAttributes.MessagingMessageId)?.ToString(), id, StringComparison.Ordinal);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            wait.CancelAfter(TimeSpan.FromSeconds(5));
            var ended = await spans.WaitForAsync($"process {queue}", x => x.Any(OfJob), wait.Token);
            ended.Where(OfJob).ShouldHaveSingleItem().GetTagItem(WarpTelemetryAttributes.WarpJobStatus).ShouldBe("taken-over");
        }

        // The active-jobs count is back down: the job was counted once and released once.
        Interlocked.Read(ref active).ShouldBe(0);
    }

    private static async Task WaitForBothHandlersAsync(TakenOverSignal signal)
    {
        (await signal.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the first handler never started");
        (await signal.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the second handler never started");
    }

    // What StaleJobRecovery taking the job back and another claim taking it again leave on the row: a new run id,
    // the other worker's stamp and a fresh keep-alive, still Processing. Returns the row as the second run holds it.
    private static async Task<TakenOverRow> TakeOverAsync(WarpTestServer server, Guid jobId)
    {
        var runId = Guid.NewGuid();
        var workerId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var context = server.CreateContext())
        {
            await context.Set<Job>()
                .Where(x => x.Id == jobId)
                .ExecuteUpdateAsync(
                    x => x
                        .SetProperty(p => p.RunId, runId)
                        .SetProperty(p => p.CurrentWorkerId, workerId)
                        .SetProperty(p => p.LastKeepAlive, now),
                    Ct);
        }

        return new TakenOverRow(await server.GetJob(jobId), await EventsAsync(server.CreateContext(), jobId));
    }

    // What StaleJobRecovery leaves on a job it takes back: Enqueued, run id, worker and keep-alive cleared, so a claim
    // (here the same group's) can take it again.
    private static async Task TakeBackAsync(WarpTestServer server, Guid jobId)
    {
        await using var context = server.CreateContext();
        await context.Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(
                x => x
                    .SetProperty(p => p.CurrentState, State.Enqueued)
                    .SetProperty(p => p.RunId, (Guid?)null)
                    .SetProperty(p => p.CurrentWorkerId, (Guid?)null)
                    .SetProperty(p => p.LastKeepAlive, (DateTime?)null),
                Ct);
    }

    // The job's log events other than the "Processing" row, which the monitor writes whenever its tick comes round.
    private static async Task<List<string>> EventsAsync(TestContext context, Guid jobId)
    {
        await using (context)
        {
            return await context.Set<JobLog>()
                .AsNoTracking()
                .Where(x => x.JobId == jobId)
                .Where(x => x.EventType != "Processing")
                .OrderBy(x => x.EventType)
                .Select(x => x.EventType)
                .ToListAsync(Ct);
        }
    }

    // The monitor's save of log rows it had taken from the group's other job, or from this one before a tick it was
    // found taken over in (that tick drops this run's rows, rule 6.14): it can follow the mark. It inserts
    // log rows and nothing else; any write of the attempt's end touches the job row in the same command (the single
    // worker's finalizing save) or reads it (dispatcher mode, after a refused completion), and is still caught.
    private static bool IsMonitorLogSave(RecordedStatement statement) =>
        statement.Sql
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => !x.StartsWith("SET ", StringComparison.OrdinalIgnoreCase))
            .All(x => x.StartsWith("INSERT INTO", StringComparison.OrdinalIgnoreCase)
                && (x.Contains("job_log", StringComparison.Ordinal) || x.Contains("JobLog", StringComparison.Ordinal)));

    // Whether a command carries the job's id: as a parameter of its own, in an array of ids, or in a JSON document of them.
    private static bool Names(RecordedStatement statement, Guid jobId) =>
        statement.Parameters.Any(x => x switch
        {
            Guid id => id == jobId,
            IEnumerable<Guid> ids => ids.Contains(jobId),
            string text => text.Contains(jobId.ToString(), StringComparison.OrdinalIgnoreCase),
            _ => false,
        });

    private Task<WarpTestServer> StartAsync(TakenOverSignal signal, bool useDispatcher, Action<IServiceCollection>? configureServices = null) =>
        WarpTestServer.StartAsync(
            Fixture,
            config =>
            {
                // The single-worker half is the point of the false case.
                config.UseDispatcher = useDispatcher;
                config.WorkerCount = 2;
                config.CancellationCheckInterval = TimeSpan.FromMilliseconds(200);
            },
            services =>
            {
                services.AddSingleton(signal);
                configureServices?.Invoke(services);
            });

    // The row as the second run holds it, the job's log as the takeover left it, and no error occurrence for it.
    private async Task AssertRowAndLogAsync(Guid jobId, TakenOverRow secondRun)
    {
        await using var context = Fixture.CreateContext();
        var row = await context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .SingleAsync(Ct);
        row.CurrentState.ShouldBe(State.Processing);
        row.RunId.ShouldBe(secondRun.Job.RunId);
        row.CurrentWorkerId.ShouldBe(secondRun.Job.CurrentWorkerId);
        row.LastKeepAlive.ShouldBe(secondRun.Job.LastKeepAlive);
        row.CancellationMode.ShouldBe(CancellationMode.None);

        // No ending of the old attempt: the job's log is as the takeover left it.
        (await EventsAsync(Fixture.CreateContext(), jobId)).ShouldBe(secondRun.Events);

        (await context.Set<ErrorOccurrence>().AsNoTracking().Where(x => x.JobId == jobId).CountAsync(Ct)).ShouldBe(0);

        // Nor one ErrorGroupAggregator already folded out of the inbox: no job in these tests fails.
        (await context.Set<ErrorGroup>().AsNoTracking().Where(x => x.Source == ErrorSource.Job).CountAsync(Ct)).ShouldBe(0);
    }

    private async Task AssertBelongsToTheSecondRunAsync(Guid jobId, TakenOverRow secondRun)
    {
        await AssertRowAndLogAsync(jobId, secondRun);
        await using var context = Fixture.CreateContext();

        // The other job's success is the only outcome counted.
        var counters = await context.Set<Counter>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith("stats:"))
            .Select(x => new { x.Key, Value = (long)x.Value })
            .ToListAsync(Ct);
        var statistics = await context.Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith("stats:"))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(Ct);
        var outcomes = counters
            .Concat(statistics)
            .Where(x => !x.Key.StartsWith(OutcomeStatKeys.SucceededBuckets, StringComparison.Ordinal))
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Sum(y => y.Value), StringComparer.Ordinal);
        outcomes.ShouldBe(new Dictionary<string, long> { [OutcomeStatKeys.Succeeded] = 1 });
    }

    private sealed record TakenOverRow(Job Job, List<string> Events);

    // Once closed for a job, fails every keep-alive renewal that sends it, until one also sends the run it was opened for.
    // Installed on the provider's queries (forwarding everything else), not as an EF interceptor: an interceptor is part
    // of the context's options, so each host would add an EF internal service provider to the process's cached count.
    internal sealed class RenewalGate
    {
        private readonly Lock _lock = new();
        private Guid? _jobId;
        private Guid? _openFor;

        public void Close(Guid jobId)
        {
            lock (_lock)
            {
                _jobId = jobId;
            }
        }

        public void OpenFor(Guid runId)
        {
            lock (_lock)
            {
                _openFor = runId;
            }
        }

        public void Install(IServiceCollection services)
        {
            var queries = services.Last(x => x.ServiceType == typeof(IWarpSqlQueries<TestContext>));
            services.Remove(queries);
            services.Add(new ServiceDescriptor(
                typeof(IWarpSqlQueries<TestContext>),
                x => RenewalGateProxy.Wrap((IWarpSqlQueries<TestContext>)Resolve(queries, x), this),
                queries.Lifetime));
        }

        public bool Refuses(IReadOnlyList<JobRunOwner> runs)
        {
            lock (_lock)
            {
                return _jobId is { } jobId
                    && runs.Any(x => x.JobId == jobId)
                    && !(_openFor is { } runId && runs.Any(x => x.RunId == runId));
            }
        }

        private static object Resolve(ServiceDescriptor descriptor, IServiceProvider services) =>
            descriptor.ImplementationInstance
                ?? descriptor.ImplementationFactory?.Invoke(services)
                ?? ActivatorUtilities.CreateInstance(services, descriptor.ImplementationType!);
    }

    // Forwards every query to the provider's, failing the renewals the gate refuses. Not sealed: DispatchProxy.Create
    // derives from it.
    internal class RenewalGateProxy : DispatchProxy
    {
        private IWarpSqlQueries<TestContext> _target = null!;
        private RenewalGate _gate = null!;

        public static IWarpSqlQueries<TestContext> Wrap(IWarpSqlQueries<TestContext> target, RenewalGate gate)
        {
            var proxy = Create<IWarpSqlQueries<TestContext>, RenewalGateProxy>();
            var self = (RenewalGateProxy)(object)proxy;
            self._target = target;
            self._gate = gate;

            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (string.Equals(targetMethod.Name, nameof(IWarpSqlQueries<TestContext>.RenewRunningJobsAndReportAsync), StringComparison.Ordinal)
                && args?[1] is IReadOnlyList<JobRunOwner> runs)
            {
                return _gate.Refuses(runs) ? Task.FromException<RunningJobRenewal>(Held()) : GatedAsync((Task<RunningJobRenewal>)Forward(targetMethod, args)!, runs);
            }

            return Forward(targetMethod, args);
        }

        private static InvalidOperationException Held() => new("Injected failure: the job's renewal is held until its second run is registered");

        // A renewal let through before the gate closed can still run its statement after the take-back (on a server
        // database it may wait behind the take-back's row lock) and find the first run lost while it is the job's only
        // watch. Its result is held too, so only a renewal sent for the second run reports anything about the job.
        private async Task<RunningJobRenewal> GatedAsync(Task<RunningJobRenewal> renewal, IReadOnlyList<JobRunOwner> runs)
        {
            var result = await renewal;
            if (_gate.Refuses(runs))
            {
                throw Held();
            }

            return result;
        }

        private object? Forward(MethodInfo targetMethod, object?[]? args)
        {
            try
            {
                return targetMethod.Invoke(_target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
