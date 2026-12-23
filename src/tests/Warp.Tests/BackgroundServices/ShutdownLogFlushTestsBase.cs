using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Core.BackgroundServices;
using Warp.Core.Data.Entities;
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
    // produced after that (the service's own stopping line, the Stopped lifecycle row) have no row to belong to and
    // are dropped. The final flush used to try them and report a "flush failed" warning at every shutdown.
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

    // A log write already running when the host stops is let finish before the instance rows are deleted. Side by
    // side the two deadlock on SQL Server (log row and instance row, taken in opposite order), and the stop waited
    // seconds for the deadlock monitor. The lease does not wait: it is the failover lever.
    [TimedFact]
    public async Task HostShutdown_LogWriteInFlight_LeaseDeletedAtOnceInstanceOnlyAfterTheWrite()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var gate = new HeldLogWrite();

        var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: cfg => cfg.AddBackgroundService<HeldLogWriteService>(),
            configureServices: services =>
            {
                services.AddSingleton(gate);
                services.AddScoped<IBackgroundServiceLogStore, HoldingLogStore>();
            });

        await gate.Entered.Task.WaitAsync(ct);
        var stopTask = server.DisposeAsync().AsTask();
        bool instanceExists;
        try
        {
            await WarpTestServer.WaitUntil(
                async () => !await Fixture.CreateContext().Set<BackgroundServiceLease>().AnyAsync(ct),
                timeout: TimeSpan.FromSeconds(8),
                ct: ct);
            instanceExists = await Fixture.CreateContext().Set<BackgroundServiceInstance>().AnyAsync(ct);
        }
        finally
        {
            gate.Release.TrySetResult();
            await stopTask;
        }

        instanceExists.ShouldBeTrue("the instance row must outlive the log write in flight");
        (await Fixture.CreateContext().Set<BackgroundServiceInstance>().AnyAsync(ct)).ShouldBeFalse();
    }

    // At stop the host deletes the instance rows by server. The supervisor deleting its own by key beside it takes
    // the row's two indexes in the opposite order, and the two deadlock on SQL Server.
    [TimedFact]
    public async Task HostShutdown_SupervisorEnds_DoesNotDeleteTheInstanceByKey()
    {
        var state = new MismatchedStateService();

        var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: cfg => cfg.AddBackgroundService<HeldLogWriteService>(),
            configureServices: services => services.AddSingleton<IBackgroundServiceStateService>(state));
        await state.Registered.Task.WaitAsync(Xunit.TestContext.Current.CancellationToken);

        await server.DisposeAsync();

        state.Deletes.ShouldBe(0);
    }

    // Registration reports a configuration mismatch, so the supervisor ends at once; counts deletes by key.
    private sealed class MismatchedStateService : IBackgroundServiceStateService
    {
        private int _deletes;

        public TaskCompletionSource Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Deletes => Volatile.Read(ref _deletes);

        public Task<RegistrationOutcome> RegisterAsync(string serviceName, ServiceScope declaredScope, CancellationToken ct)
        {
            Registered.TrySetResult();

            return Task.FromResult(RegistrationOutcome.ConfigurationMismatch);
        }

        public Task SetStatusAsync(string serviceName, BackgroundServiceStatus status, CancellationToken ct) => Task.CompletedTask;

        public Task RecordFaultAsync(string serviceName, Exception ex, CancellationToken ct) => Task.CompletedTask;

        public Task ResetRestartCountAsync(string serviceName, CancellationToken ct) => Task.CompletedTask;

        public Task DeleteAsync(string serviceName, CancellationToken ct)
        {
            Interlocked.Increment(ref _deletes);

            return Task.CompletedTask;
        }

        public Task<ServiceScope?> GetDefinedScopeAsync(string serviceName, CancellationToken ct) => Task.FromResult<ServiceScope?>(null);
    }
}

public sealed class HeldLogWriteService : WarpBackgroundService
{
    public override ServiceScope Scope => ServiceScope.Singleton;

    protected override Task ExecuteAsync(CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct);
}

public sealed class HeldLogWrite
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

// Holds the first log write (the service's own "lease acquired" line) until released.
public sealed class HoldingLogStore(HeldLogWrite gate) : IBackgroundServiceLogStore
{
    public async Task InsertManyAsync(IReadOnlyList<BackgroundServiceLog> entries, CancellationToken ct)
    {
        gate.Entered.TrySetResult();
        await gate.Release.Task;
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
