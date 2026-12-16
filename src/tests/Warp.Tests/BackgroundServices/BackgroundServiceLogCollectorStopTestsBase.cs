using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.Data.Entities;
using Warp.Tests.Fixtures;
using Warp.Tests.Observability;
using Warp.Worker.BackgroundServices;

namespace Warp.Tests.BackgroundServices;

// The final flush at stop treats a failure as expected only when the instance row is gone (the host deleted it
// before waiting on user code). Any other failure of that flush must still be a Warning.
[GenerateDatabaseTests]
public abstract class BackgroundServiceLogCollectorStopTestsBase : IAsyncLifetime
{
    private const string ServiceName = "CollectorStopService";

    private readonly IDatabaseFixture _fixture;

    protected BackgroundServiceLogCollectorStopTestsBase(IDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task StopAsync_FinalFlushFailsWhileInstanceRowExists_LogsWarning()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var serverId = Guid.NewGuid();
        await _fixture.SeedServerAsync(serverId, ct: ct);
        await using (var ctx = _fixture.CreateContext())
        {
            var now = DateTime.UtcNow;
            ctx.Set<BackgroundServiceDefinition>().Add(new BackgroundServiceDefinition
            {
                Name = ServiceName,
                DeclaredScope = ServiceScope.PerServer,
                FirstSeenAt = now,
                LastSeenAt = now,
            });
            ctx.Set<BackgroundServiceInstance>().Add(new BackgroundServiceInstance
            {
                ServerId = serverId,
                ServiceName = ServiceName,
                DeclaredScope = ServiceScope.PerServer,
                Status = BackgroundServiceStatus.Running,
                StartedAt = now,
                LastHeartbeatAt = now,
            });
            await ctx.SaveChangesAsync(ct);
        }

        var logs = new CapturingLoggerProvider();
        var collector = CreateCollector(serverId, logs);
        collector.Enqueue(BackgroundServiceLogSource.User, LogLevel.Information, "last line", null);

        await collector.StopAsync(CancellationToken.None);

        logs.Logs
            .Where(x => x.Level == LogLevel.Warning)
            .Select(x => x.Message)
            .ShouldBe([$"BackgroundServiceLogCollector: flush failed for service {ServiceName}"]);
    }

    [TimedFact]
    public async Task StopAsync_FinalFlushFailsAfterInstanceRowRemoved_LogsNoWarning()
    {
        var logs = new CapturingLoggerProvider();
        var collector = CreateCollector(Guid.NewGuid(), logs);
        collector.Enqueue(BackgroundServiceLogSource.User, LogLevel.Information, "last line", null);

        await collector.StopAsync(CancellationToken.None);

        logs.Logs
            .Where(x => x.Level >= LogLevel.Warning)
            .ShouldBeEmpty();
        logs.Logs
            .Where(x => x.Level == LogLevel.Debug)
            .Select(x => x.Message)
            .ShouldBe([$"BackgroundServiceLogCollector: instance row of service {ServiceName} already removed at stop; dropped 1 entries"]);
    }

    // While the service is still stopping, the periodic flush (not cancelled) can hit the removed instance too.
    [TimedFact]
    public async Task FlushAsync_MarkedStoppingAndInstanceRowRemoved_LogsNoWarning()
    {
        var logs = new CapturingLoggerProvider();
        var collector = CreateCollector(Guid.NewGuid(), logs);
        collector.Enqueue(BackgroundServiceLogSource.User, LogLevel.Information, "stopping line", null);
        await collector.MarkStopping();

        await collector.FlushAsync(Xunit.TestContext.Current.CancellationToken);

        logs.Logs
            .Where(x => x.Level >= LogLevel.Warning)
            .ShouldBeEmpty();
    }

    // Before the host stops, a removed instance row is not expected: it still warns.
    [TimedFact]
    public async Task FlushAsync_NotStoppingAndInstanceRowMissing_LogsWarning()
    {
        var logs = new CapturingLoggerProvider();
        var collector = CreateCollector(Guid.NewGuid(), logs);
        collector.Enqueue(BackgroundServiceLogSource.User, LogLevel.Information, "running line", null);

        await collector.FlushAsync(Xunit.TestContext.Current.CancellationToken);

        logs.Logs
            .Where(x => x.Level == LogLevel.Warning)
            .Select(x => x.Message)
            .ShouldBe([$"BackgroundServiceLogCollector: flush failed for service {ServiceName}"]);
    }

    private BackgroundServiceLogCollector CreateCollector(Guid serverId, CapturingLoggerProvider logs)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IBackgroundServiceLogStore>(new FailingLogStore());
        services.AddScoped<IWarpServerContext>(_ => new FixtureServerContext(_fixture.CreateContext()));
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        return new BackgroundServiceLogCollector(
            ServiceName,
            serverId,
            LogLevel.Information,
            scopeFactory,
            TimeProvider.System,
            logs.CreateLogger("collector"));
    }

    private sealed class FailingLogStore : IBackgroundServiceLogStore
    {
        public Task InsertManyAsync(IReadOnlyList<BackgroundServiceLog> entries, CancellationToken ct)
            => throw new InvalidOperationException("Injected: the log insert failed");
    }

    private sealed class FixtureServerContext(DbContext context) : IWarpServerContext
    {
        public DbContext Context { get; } = context;
    }
}
