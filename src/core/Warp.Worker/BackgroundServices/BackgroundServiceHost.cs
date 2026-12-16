using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.Events;

namespace Warp.Worker.BackgroundServices;

/// <summary>
/// <see cref="BackgroundService"/> that drives every registered <see cref="WarpBackgroundService"/>.
/// Mirrors <c>ServerTaskHost</c> — discovers services from DI at construction time, creates one
/// <see cref="BackgroundServiceSupervisor{TContext}"/> per service, and runs them all via
/// <c>Task.WhenAll</c>.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Worker hot path untouched (§0.2 / §6.1).</strong> This host is a parallel hosted
/// service. It does NOT touch <c>WarpWorkerService</c>, <c>WarpDispatcher</c>, or any
/// <c>IServerTask</c> execution path.
/// </para>
/// </remarks>
internal sealed class BackgroundServiceHost<TContext> : BackgroundService
    where TContext : DbContext
{
    private readonly List<BackgroundServiceSupervisor<TContext>> _supervisors = [];
    private readonly List<BackgroundServiceLogCollector> _collectors = [];
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<BackgroundServiceHost<TContext>> _logger;
    private readonly WarpStartupGate? _startupGate;

    // Guards against duplicate provider registration when the host is recreated in tests.
    // ILoggerFactory.AddProvider is cumulative — calling it twice for the same category
    // results in duplicate log rows in the BackgroundServiceLog table.
    private readonly Dictionary<string, BackgroundServiceLoggerProvider> _registeredLogCategories = new(StringComparer.Ordinal);

    // The 8.0 constructor, kept so code built against it still binds. Without a startup gate the host behaves as
    // if registration had completed in StartAsync (RequireDatabaseAtStartup on).
    public BackgroundServiceHost(
        IServiceScopeFactory scopes,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider time,
        ILoggerFactory loggerFactory,
        IOptions<WarpConfiguration> warpConfig,
        IOptions<WarpServerConfiguration> workerConfig,
        ServerTaskSignals<TContext> signals,
        IBackgroundServiceStatusObserver statusObserver,
        ILogger<BackgroundServiceHost<TContext>> logger)
        : this(scopes, time, loggerFactory, warpConfig, workerConfig, signals, statusObserver, logger, startupGate: null)
    {
    }

    public BackgroundServiceHost(
        IServiceScopeFactory scopes,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider time,
        ILoggerFactory loggerFactory,
        IOptions<WarpConfiguration> warpConfig,
        IOptions<WarpServerConfiguration> workerConfig,
        ServerTaskSignals<TContext> signals,
        IBackgroundServiceStatusObserver statusObserver,
        ILogger<BackgroundServiceHost<TContext>> logger,
        WarpStartupGate? startupGate)
    {
        _scopes = scopes;
        _logger = logger;
        _startupGate = startupGate;

        var leaseTtl = workerConfig.Value.BackgroundServiceLeaseTtl ?? WarpServerConfiguration.DefaultBackgroundServiceLeaseTtl;
        var acquirePollInterval = workerConfig.Value.BackgroundServiceAcquirePollInterval ?? TimeSpan.FromSeconds(15);
        var logFlushInterval = workerConfig.Value.LogFlushInterval;

        using var metadataScope = scopes.CreateScope();
        var services = metadataScope.ServiceProvider.GetServices<WarpBackgroundService>();

        foreach (var service in services)
        {
            var serviceType = service.GetType();
            var categoryName = LoggerCategory(serviceType);

            var collector = new BackgroundServiceLogCollector(
                service.Name,
                workerConfig.Value.ServerId,
                service.MinLogLevel,
                scopes,
                time,
                loggerFactory.CreateLogger($"Warp.Worker.BackgroundServices.Collector[{service.Name}]"));

            // Add the per-service log provider to the global ILoggerFactory so that when the
            // user service's DI-resolved ILogger<T> logs, those entries flow into the collector.
            // The provider's CreateLogger(category) returns NullLogger for everything that doesn't
            // exactly match this service's category name, bounding the pollution.
            // One provider per category (class): ILoggerFactory.AddProvider is cumulative, so a second provider
            // for the same category would duplicate rows. Two services of one class each register their own
            // collector on it, keyed by service name (the supervisor marks which one is running).
            if (!_registeredLogCategories.TryGetValue(categoryName, out var loggerProvider))
            {
                loggerProvider = new BackgroundServiceLoggerProvider(categoryName);
                _registeredLogCategories.Add(categoryName, loggerProvider);
                loggerFactory.AddProvider(loggerProvider);
            }

            loggerProvider.AddService(service.Name, service.MinLogLevel, collector);

            IBackgroundServiceStrategy strategy = service.Scope switch
            {
                ServiceScope.PerServer => new PerServerServiceStrategy(),
                ServiceScope.Singleton => new SingletonServiceStrategy<TContext>(
                    service.Name,
                    scopes,
                    leaseTtl,
                    signals),
                _ => new PerServerServiceStrategy(),
            };

            var supervisorLogger = loggerFactory.CreateLogger(
                $"Warp.Worker.BackgroundServices.Supervisor[{service.Name}]");

            var lifecycleLogger = new BackgroundServiceLifecycleLogger(collector);

            var supervisor = new BackgroundServiceSupervisor<TContext>(
                service,
                strategy,
                scopes,
                time,
                acquirePollInterval,
                logFlushInterval,
                supervisorLogger,
                collector,
                lifecycleLogger,
                statusObserver);

            _supervisors.Add(supervisor);
            _collectors.Add(collector);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_supervisors.Count == 0)
        {
            return;
        }

        // Not before the server is registered: with RequireDatabaseAtStartup off and the database unreachable at
        // startup, registration retries in the background and this loop starts when it succeeds.
        if (!await WarpStartupGate.WaitForServerAsync(_startupGate, stoppingToken))
        {
            return;
        }

        var tasks = _supervisors
            .Select(s => s.RunAsync(stoppingToken));

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown — all supervisors observed the cancellation.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // A server that never registered (RequireDatabaseAtStartup off, database still unreachable) took no lease.
        if (_supervisors.Count > 0 && (_startupGate is null || _startupGate.IsOpen))
        {
            // Fire-and-forget: DELETE BackgroundServiceLease and BackgroundServiceInstance rows
            // for @me immediately, before waiting on user code. This is the graceful-shutdown
            // failover lever — a hung ExecuteAsync must not strand the lease.
            // Use a short-budget CTS independent of both the host and the passed CT.
            // Collectors first: no log write may run beside the instance delete (see MarkStopping).
            var logWritesEnded = Task.WhenAll(_collectors.Select(x => x.MarkStopping()));

            _ = DeleteLeaseAndInstanceRowsAsync(logWritesEnded);
        }

        await base.StopAsync(cancellationToken);
    }

    private async Task DeleteLeaseAndInstanceRowsAsync(Task logWritesEnded)
    {
        using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var configScope = _scopes.CreateScope();
        var serverId = configScope.ServiceProvider.GetRequiredService<IOptions<WarpServerConfiguration>>().Value.ServerId;

        try
        {
            using var scope = _scopes.CreateScope();
            var ctx = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

            await ctx.Set<Warp.Core.Data.Entities.BackgroundServiceLease>()
                .Where(x => x.HolderServerId == serverId)
                .ExecuteDeleteAsync(cleanupCts.Token);

            // Only a log write already running, never user code; the lease is gone, so failover does not wait for it.
            await logWritesEnded.WaitAsync(cleanupCts.Token);

            await ctx.Set<Warp.Core.Data.Entities.BackgroundServiceInstance>()
                .Where(x => x.ServerId == serverId)
                .ExecuteDeleteAsync(cleanupCts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort — TTL covers it on hard kill.
            _logger.LogWarning(
                ex,
                "BackgroundServiceHost: best-effort cleanup of lease/instance rows for server {ServerId} failed",
                serverId);
        }
    }

    // The category ILogger<T> asks a provider for: the type's full name without generic arity or arguments, nested
    // types joined with '.' (Microsoft.Extensions.Logging's TypeNameHelper). Type.FullName differs for a generic or
    // nested service, whose logs would otherwise never be captured.
    internal static string LoggerCategory(Type type)
    {
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        var name = definition.FullName ?? definition.Name;

        return Regex.Replace(name, "`[0-9]+", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(1)).Replace('+', '.');
    }
}
