using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Core.BackgroundServices;
using Warp.Tests.Fixtures;
using Warp.Tests.Observability;

namespace Warp.Tests.BackgroundServices;

[GenerateDatabaseTests]
public abstract class ShutdownLogFlushTestsBase : IntegrationTestBase
{
    protected ShutdownLogFlushTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    // The host deletes the instance row at stop before it waits on user code (the failover lever), so entries
    // produced after that delete (the service's own stopping line, the Stopped lifecycle row) cannot be inserted:
    // the log table has an FK to the instance. The final flush used to report that as a "flush failed" warning
    // at every shutdown.
    [TimedFact]
    public async Task HostShutdown_LogsWrittenAfterInstanceDeleted_NoFlushWarning()
    {
        var signal = new StoppingLoggerSignal();
        var logs = new CapturingLoggerProvider();

        var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: cfg => cfg.AddBackgroundService<StoppingLoggerService>(),
            configureServices: services =>
            {
                services.AddSingleton(signal);
                services.AddSingleton<ILoggerProvider>(logs);
            });

        var reached = await signal.Running.WaitAsync(TimeSpan.FromSeconds(8), Xunit.TestContext.Current.CancellationToken);
        reached.ShouldBeTrue("StoppingLoggerService must reach ExecuteAsync");

        var stopTask = server.DisposeAsync().AsTask();

        // Pin the service until the host's stop-time delete has removed the instance row.
        try
        {
            await server.WaitForBackgroundServiceDeleted(nameof(StoppingLoggerService), timeout: TimeSpan.FromSeconds(8));
        }
        finally
        {
            signal.CanFinish.Release();
            await stopTask;
        }

        logs.Logs
            .Where(x => x.Category.Contains($"Collector[{nameof(StoppingLoggerService)}]", StringComparison.Ordinal))
            .Where(x => x.Level >= LogLevel.Warning)
            .Select(x => x.Message)
            .ShouldBeEmpty();
    }
}

public sealed class StoppingLoggerService : WarpBackgroundService
{
    private readonly StoppingLoggerSignal _signal;
    private readonly ILogger<StoppingLoggerService> _logger;

    public StoppingLoggerService(StoppingLoggerSignal signal, ILogger<StoppingLoggerService> logger)
    {
        _signal = signal;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = ct.Register(() => cancelled.TrySetResult());
        _signal.Running.Release();

        await cancelled.Task;
        await _signal.CanFinish.WaitAsync(Xunit.TestContext.Current.CancellationToken);
        _logger.LogInformation("StoppingLoggerService stopping");
    }
}

public sealed class StoppingLoggerSignal
{
    public SemaphoreSlim Running { get; } = new(0);

    public SemaphoreSlim CanFinish { get; } = new(0);
}
