using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Worker;

// #560: the dashboard's Processing count is the job table's Processing rows, which hold more than the jobs whose
// handler is running: a job prefetched into the dispatcher's channel (Processing from its claim, no worker has started
// it) and, for a moment, a finished job waiting for its group's completion batch. So the count can pass the number of
// workers. The heartbeat now reports each server's running handlers from its running-job monitors, and the status
// carries their sum. The heartbeat is driven by hand (HealthCheckInterval = null), so each reading is deterministic.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class RunningJobCountIntegrationTestsBase : IntegrationTestBase
{
    protected RunningJobCountIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task GetWarpStatus_JobPrefetchedBehindTheOnlyWorker_CountsTwoProcessingAndOneRunning()
    {
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(barrier);
        var publisher = server.CreatePublisher();
        await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(Ct);
        DashboardStatistics status;

        // The handlers are released whatever happens: the host's stop never cancels a job's token, so a handler
        // left pinned by a failed step holds the server's dispose past the test's budget, and the failure
        // would surface only as a timeout.
        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the handler never started");

            // Claimed into the channel behind the pinned worker: Processing, and not started.
            var prefetched = await publisher.Enqueue(new BarrierRequest());
            await publisher.SaveChangesAsync(Ct);
            await server.WaitForJobState(prefetched, State.Processing);
            await server.RunHeartbeatOnceAsync(Ct);

            status = await new DashboardStatsService<TestContext>(server.CreateContext(), TimeProvider.System).GetWarpStatus();
        }
        finally
        {
            barrier.CanFinish.Release(2);
        }

        // One worker: the job table says two, the handlers running say one.
        status.Processing.ShouldBe(2);
        status.RunningJobs.ShouldBe(1);
        await server.WaitForCompletion();
    }

    [TimedFact]
    public async Task GetWarpStatus_HandlerReturnedSinceTheLastBeat_ReportsNoneRunning()
    {
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(barrier);
        var publisher = server.CreatePublisher();
        await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(Ct);
        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the handler never started");
            await server.RunHeartbeatOnceAsync(Ct);
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        await server.WaitForCompletion();
        await server.RunHeartbeatOnceAsync(Ct);

        var status = await new DashboardStatsService<TestContext>(server.CreateContext(), TimeProvider.System).GetWarpStatus();

        // Every beat writes the count, so the beat after the handler returned stored 0 over the 1.
        status.RunningJobs.ShouldBe(0);
    }

    // A handler that ignores its token: the monitor stops watching the job once it has cancelled it, and the
    // handler still holds its worker until it returns, so it is still running. Both worker modes.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetWarpStatus_CancelledHandlerStillRunning_StillCountsIt(bool useDispatcher)
    {
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(barrier, useDispatcher);
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new CancelledThenPinnedRequest());
        await publisher.SaveChangesAsync(Ct);
        DashboardStatistics status;
        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the handler never started");
            await server.CreateCommandService().CancelJob(jobId);

            // Released again once the handler has seen its token cancelled, which the monitor does after it has
            // stopped watching the job; the handler then waits, still running.
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the handler was never cancelled");
            await server.RunHeartbeatOnceAsync(Ct);

            status = await new DashboardStatsService<TestContext>(server.CreateContext(), TimeProvider.System).GetWarpStatus();
        }
        finally
        {
            barrier.CanFinish.Release();
        }

        status.RunningJobs.ShouldBe(1);
        await server.WaitForJobState(jobId, State.Failed);
    }

    // Two passes for one server can overlap (the loop's beat and a RunOnce, as on CI): both are held right after
    // their update found no row, so both insert, and the second fails on the key. Neither beat may fail for it.
    [TimedFact]
    public async Task RunHeartbeatOnce_TwoPassesRaceToInsertTheGauge_BothSucceedAndOneRowIsWritten()
    {
        var pin = new GaugeWritePin(arrivals: 2);
        var logs = new Warp.Tests.Observability.CapturingLoggerProvider();
        await using var server = await StartAsync(new BarrierSignal(), services =>
        {
            services.AddServerContextInterceptor(pin);
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs);
        });

        await Task.WhenAll(server.RunHeartbeatOnceAsync(Ct), server.RunHeartbeatOnceAsync(Ct));

        pin.Arrived.ShouldBe(2);
        (await CountGaugesAsync()).ShouldBe(1);

        // The lost insert is not an error: the update-else-insert takes it in, so the beat's catch-all never sees it.
        logs.Logs
            .Where(x => x.Category.Contains("Heartbeat", StringComparison.Ordinal))
            .Where(x => x.Level >= Microsoft.Extensions.Logging.LogLevel.Warning)
            .Select(x => x.Message)
            .ShouldBeEmpty();
        var status = await new DashboardStatsService<TestContext>(server.CreateContext(), TimeProvider.System).GetWarpStatus();
        status.RunningJobs.ShouldBe(0);
    }

    // Overlapping passes write in any order. Pass A stores 0 and is held before it ends; pass B stores 1 while a
    // handler runs; then A ends. Once the handler has returned, the next beat must store 0: nothing may remember a
    // count as already written (a cache of it once kept the stored 1 for good).
    [TimedFact]
    public async Task RunHeartbeatOnce_PassesOverlappedAndTheHandlerReturned_NextBeatStoresTheTrueCount()
    {
        var barrier = new BarrierSignal();
        var pin = new HoldFirstGaugeInsert();
        await using var server = await StartAsync(barrier, services => services.AddServerContextInterceptor(pin));
        var passA = server.RunHeartbeatOnceAsync(Ct);
        (await pin.Held.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("pass A never wrote the gauge");
        var publisher = server.CreatePublisher();
        await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(Ct);
        try
        {
            (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the handler never started");
            await server.RunHeartbeatOnceAsync(Ct);
        }
        finally
        {
            pin.Release();
            barrier.CanFinish.Release();
        }

        await passA;
        await server.WaitForCompletion();
        (await ReadGaugeAsync()).ShouldBe(1);

        await server.RunHeartbeatOnceAsync(Ct);

        (await ReadGaugeAsync()).ShouldBe(0);
    }

    [TimedFact]
    public async Task RunHeartbeatOnce_GaugeWriteFails_BeatSucceedsAndTheNextBeatWritesIt()
    {
        var fault = new FailFirstGaugeWrite();
        await using var server = await StartAsync(new BarrierSignal(), services => services.AddServerContextInterceptor(fault));
        await server.RunHeartbeatOnceAsync(Ct);
        fault.Failures.ShouldBe(1);
        (await CountGaugesAsync()).ShouldBe(0);

        await server.RunHeartbeatOnceAsync(Ct);

        (await CountGaugesAsync()).ShouldBe(1);
    }

    // A host that sets its own ServerId can find a gauge an earlier process left behind. Every server writes its count
    // at every beat, one without a worker too, so the leftover is overwritten at the first beat.
    [TimedFact]
    public async Task RunHeartbeatOnce_ServerWithoutAWorkerAndALeftoverGauge_StoresZero()
    {
        var serverId = Guid.NewGuid();
        await using (var context = Fixture.CreateContext())
        {
            context.Set<Statistic>().Add(new Statistic { Key = ServerGaugeKeys.RunningJobs(serverId), Value = 3 });
            await context.SaveChangesAsync(Ct);
        }

        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            config =>
            {
                config.ServerId = serverId;
                config.RunWorker = false;
                config.HealthCheckInterval = null;
            });

        await server.RunHeartbeatOnceAsync(Ct);

        (await ReadGaugeAsync()).ShouldBe(0);
        var status = await new DashboardStatsService<TestContext>(server.CreateContext(), TimeProvider.System).GetWarpStatus();
        status.RunningJobs.ShouldBe(0);
    }

    [TimedFact]
    public async Task StopAsync_ServerThatReportedItsRunningJobs_RemovesTheGaugeWithTheServer()
    {
        var server = await StartAsync(new BarrierSignal());
        await server.RunHeartbeatOnceAsync(Ct);
        (await CountGaugesAsync()).ShouldBe(1);

        await server.DisposeAsync();

        (await CountGaugesAsync()).ShouldBe(0);
    }

    private Task<WarpTestServer> StartAsync(BarrierSignal barrier, Action<IServiceCollection> configureServices) =>
        WarpTestServer.StartAsync(
            Fixture,
            config =>
            {
                config.WorkerCount = 1;
                config.HealthCheckInterval = null;
            },
            services =>
            {
                services.AddSingleton(barrier);
                configureServices(services);
            });

    private Task<WarpTestServer> StartAsync(BarrierSignal barrier, bool useDispatcher = true) =>
        WarpTestServer.StartAsync(
            Fixture,
            config =>
            {
                config.UseDispatcher = useDispatcher;
                config.WorkerCount = 1;
                config.PrefetchCount = useDispatcher ? 1 : null;
                config.HealthCheckInterval = null;
            },
            services => services.AddSingleton(barrier));

    private async Task<int> CountGaugesAsync()
    {
        await using var context = Fixture.CreateContext();

        return await context.Set<Statistic>()
            .Where(x => x.Key.StartsWith(ServerGaugeKeys.Prefix))
            .CountAsync(Ct);
    }

    private async Task<long> ReadGaugeAsync()
    {
        await using var context = Fixture.CreateContext();

        return await context.Set<Statistic>()
            .Where(x => x.Key.StartsWith(ServerGaugeKeys.Prefix))
            .Select(x => x.Value)
            .SingleAsync(Ct);
    }

    private static bool WritesTheGauge(DbCommand command) =>
        command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
        && command.Parameters
            .Cast<DbParameter>()
            .Any(x => x.Value is string value && value.StartsWith(ServerGaugeKeys.Prefix, StringComparison.Ordinal));

    // Holds each gauge update after it ran (and found no row) until `arrivals` passes have got there, so all of them
    // go on to insert. After the update, not before the insert: on SQLite the write gate is held while a statement
    // runs, and is free again here.
    private sealed class GaugeWritePin : DbCommandInterceptor
    {
        private readonly int _arrivals;
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public GaugeWritePin(int arrivals) => _arrivals = arrivals;

        public int Arrived => Volatile.Read(ref _arrived);

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (WritesTheGauge(command) && Interlocked.Increment(ref _arrived) <= _arrivals)
            {
                if (Volatile.Read(ref _arrived) == _arrivals)
                {
                    _all.TrySetResult();
                }

                await _all.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }

            return result;
        }
    }

    // Holds the first save that inserted the gauge, after it committed (held inside the save, its transaction would
    // keep pass B's update waiting on the row), until released.
    private sealed class HoldFirstGaugeInsert : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed = 1;

        public SemaphoreSlim Held { get; } = new(0);

        public void Release() => _release.TrySetResult();

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            var savedTheGauge = eventData.Context!.ChangeTracker
                .Entries<Statistic>()
                .Any(x => x.Entity.Key.StartsWith(ServerGaugeKeys.Prefix, StringComparison.Ordinal));
            if (savedTheGauge && Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
            {
                Held.Release();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }

            return result;
        }
    }

    private sealed class FailFirstGaugeWrite : DbCommandInterceptor
    {
        private int _failures;

        public int Failures => Volatile.Read(ref _failures);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (WritesTheGauge(command) && Interlocked.CompareExchange(ref _failures, 1, 0) == 0)
            {
                throw new InvalidOperationException("Injected failure: the gauge write could not reach the database");
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
