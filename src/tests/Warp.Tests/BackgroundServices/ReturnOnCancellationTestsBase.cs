using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.BackgroundServices;
using Warp.Tests.Fixtures;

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
        var faults = 0;
        using var listener = new MeterListener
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
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, "service_name", StringComparison.Ordinal)
                    && Equals(tag.Value, nameof(ReturnOnCancellationService)))
                {
                    Interlocked.Increment(ref faults);
                }
            }
        });
        listener.Start();

        var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: cfg => cfg.AddBackgroundService<ReturnOnCancellationService>(),
            configureServices: services => services.AddSingleton(running));

        var reached = await running.Running.WaitAsync(TimeSpan.FromSeconds(8), Xunit.TestContext.Current.CancellationToken);
        reached.ShouldBeTrue("ReturnOnCancellationService must reach ExecuteAsync");

        await server.DisposeAsync();

        Volatile.Read(ref faults).ShouldBe(0);
    }
}

public sealed class ReturnOnCancellationService : WarpBackgroundService
{
    private readonly ReturnOnCancellationSignal _signal;

    public ReturnOnCancellationService(ReturnOnCancellationSignal signal)
    {
        _signal = signal;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = ct.Register(() => cancelled.TrySetResult());
        _signal.Running.Release();

        // Returns normally on cancellation instead of throwing.
        await cancelled.Task;
    }
}

public sealed class ReturnOnCancellationSignal
{
    public SemaphoreSlim Running { get; } = new(0);
}
