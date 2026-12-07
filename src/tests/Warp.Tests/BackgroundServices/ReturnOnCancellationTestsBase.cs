using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.BackgroundServices;
using Warp.Core.Data.Entities;
using Warp.Tests.Fixtures;
using Warp.Worker.Services;

namespace Warp.Tests.BackgroundServices;

[GenerateDatabaseTests]
public abstract class ReturnOnCancellationTestsBase : IntegrationTestBase
{
    protected ReturnOnCancellationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    // The documented contract faults a return only while the token is NOT cancelled. A service that returns once
    // its token is cancelled (the docs' own `while (!ct.IsCancellationRequested)` loop) used to be recorded as a
    // fault at every host stop.
    [TimedFact]
    public async Task HostShutdown_ServiceReturnsAfterCancellation_RecordsNoFault()
    {
        var running = new ReturnOnCancellationSignal();
        using var faults = new FaultCounter(nameof(ReturnOnCancellationService));

        var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: cfg => cfg.AddBackgroundService<ReturnOnCancellationService>(),
            configureServices: services => services.AddSingleton(running));

        var reached = await running.Running.WaitAsync(TimeSpan.FromSeconds(8), Xunit.TestContext.Current.CancellationToken);
        reached.ShouldBeTrue("ReturnOnCancellationService must reach ExecuteAsync");

        await server.DisposeAsync();

        faults.Count.ShouldBe(0);
    }

    // A singleton that returns once its lease is lost takes the same path as one that throws
    // OperationCanceledException: no fault recorded, back to Waiting, and it re-acquires the lease when it is free.
    // Before the fix the return was recorded as a fault (RestartCount 1, LastError set) and went through backoff.
    [TimedFact]
    public async Task LeaseLost_SingletonReturnsAfterCancellation_WaitsAndReacquiresWithoutFault()
    {
        var signal = new ReturnOnCancellationSignal();
        var ct = Xunit.TestContext.Current.CancellationToken;
        using var faults = new FaultCounter(nameof(SingletonReturnOnCancellationService));

        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: cfg =>
            {
                cfg.AddBackgroundService<SingletonReturnOnCancellationService>();
                cfg.BackgroundServiceAcquirePollInterval = TimeSpan.FromMilliseconds(200);
                cfg.BackgroundServiceLeaseTtl = TimeSpan.FromSeconds(30);

                // The test drives heartbeat ticks itself, so lease-loss detection is deterministic.
                cfg.HealthCheckInterval = null;
            },
            configureServices: services => services.AddSingleton(signal));

        var reached = await signal.Running.WaitAsync(TimeSpan.FromSeconds(8), ct);
        reached.ShouldBeTrue("SingletonReturnOnCancellationService must reach ExecuteAsync");

        server.GetService<HeartbeatLeaseTracker>().SeedForTest([nameof(SingletonReturnOnCancellationService)]);

        // Steal the lease for a foreign server, then let one heartbeat notice it is no longer ours.
        var foreignHolder = Guid.NewGuid();
        await Fixture.SeedServerAsync(foreignHolder, "return-on-cancel-foreign-holder", ct);
        await using (var ctx = Fixture.CreateContext())
        {
            var lease = await ctx.Set<BackgroundServiceLease>()
                .Where(x => x.ServiceName == nameof(SingletonReturnOnCancellationService))
                .FirstAsync(ct);
            lease.HolderServerId = foreignHolder;
            lease.LeaseExpiresAt = DateTime.UtcNow.AddSeconds(60);
            await ctx.SaveChangesAsync(ct);
        }

        await server.RunHeartbeatOnceAsync(ct);

        await server.WaitForBackgroundServiceState(
            nameof(SingletonReturnOnCancellationService),
            BackgroundServiceStatus.Waiting,
            timeout: TimeSpan.FromSeconds(8));

        await using (var ctx = Fixture.CreateContext())
        {
            var instance = await ctx.Set<BackgroundServiceInstance>()
                .AsNoTracking()
                .Where(x => x.ServerId == server.ServerId)
                .Where(x => x.ServiceName == nameof(SingletonReturnOnCancellationService))
                .Select(x => new { x.RestartCount, x.LastError })
                .FirstAsync(ct);
            instance.RestartCount.ShouldBe(0);
            instance.LastError.ShouldBeNull();
        }

        faults.Count.ShouldBe(0);

        // Free the lease: the waiting supervisor re-acquires it and runs ExecuteAsync again.
        await using (var ctx = Fixture.CreateContext())
        {
            await ctx.Set<BackgroundServiceLease>()
                .Where(x => x.ServiceName == nameof(SingletonReturnOnCancellationService))
                .ExecuteDeleteAsync(ct);
        }

        var reacquired = await signal.Running.WaitAsync(TimeSpan.FromSeconds(8), ct);
        reacquired.ShouldBeTrue("the singleton must re-acquire the lease once it is free");
    }
}

public sealed class ReturnOnCancellationService : WarpBackgroundService
{
    private readonly ReturnOnCancellationSignal _signal;

    public ReturnOnCancellationService(ReturnOnCancellationSignal signal)
    {
        _signal = signal;
    }

    protected override Task ExecuteAsync(CancellationToken ct) => ReturnOnCancellationSignal.RunUntilCancelledAsync(_signal, ct);
}

public sealed class SingletonReturnOnCancellationService : WarpBackgroundService
{
    private readonly ReturnOnCancellationSignal _signal;

    public SingletonReturnOnCancellationService(ReturnOnCancellationSignal signal)
    {
        _signal = signal;
    }

    public override ServiceScope Scope => ServiceScope.Singleton;

    protected override Task ExecuteAsync(CancellationToken ct) => ReturnOnCancellationSignal.RunUntilCancelledAsync(_signal, ct);
}

public sealed class ReturnOnCancellationSignal
{
    public SemaphoreSlim Running { get; } = new(0);

    // Returns normally on cancellation instead of throwing.
    internal static async Task RunUntilCancelledAsync(ReturnOnCancellationSignal signal, CancellationToken ct)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = ct.Register(() => cancelled.TrySetResult());
        signal.Running.Release();

        await cancelled.Task;
    }
}

// Counts warp.background_services.faulted measurements tagged with one service name.
internal sealed class FaultCounter : IDisposable
{
    private readonly MeterListener _listener;
    private int _count;

    public FaultCounter(string serviceName)
    {
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (string.Equals(instrument.Meter.Name, "Warp", StringComparison.Ordinal)
                    && string.Equals(instrument.Name, "warp.background_services.faulted", StringComparison.Ordinal))
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, "service_name", StringComparison.Ordinal)
                    && Equals(tag.Value, serviceName))
                {
                    Interlocked.Increment(ref _count);
                }
            }
        });
        _listener.Start();
    }

    public int Count => Volatile.Read(ref _count);

    public void Dispose() => _listener.Dispose();
}
