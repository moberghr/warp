using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data;

namespace Warp.Worker.Services;

/// <summary>
/// Runs <see cref="UnhandledJobTypeCheck"/> once, when the server has registered (#558). A plain
/// <see cref="BackgroundService"/>, not an <c>IServerTask</c>: it runs once per process start, for this server's own
/// handlers and queues, and is not on the worker's fetch/execute path. It never fails or delays the host's start.
/// </summary>
internal sealed class UnhandledJobTypeStartupCheck<TContext> : BackgroundService
    where TContext : DbContext
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly UnhandledJobTypeCheck _check;
    private readonly WarpServerConfiguration _configuration;
    private readonly WarpConfiguration _resolvedConfiguration;
    private readonly ILogger<UnhandledJobTypeStartupCheck<TContext>> _logger;
    private readonly WarpStartupGate? _startupGate;

    public UnhandledJobTypeStartupCheck(
        IServiceScopeFactory scopeFactory,
        UnhandledJobTypeCheck check,
        IOptions<WarpServerConfiguration> configuration,
        IOptions<WarpConfiguration> resolvedConfiguration,
        ILogger<UnhandledJobTypeStartupCheck<TContext>> logger,
        WarpStartupGate? startupGate = null)
    {
        _scopeFactory = scopeFactory;
        _check = check;
        _configuration = configuration.Value;
        _resolvedConfiguration = resolvedConfiguration.Value;
        _logger = logger;
        _startupGate = startupGate;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting first: the check is a report, never part of the start.
        await Task.Yield();
        if (!await WarpStartupGate.WaitForServerAsync(_startupGate, stoppingToken))
        {
            return;
        }

        // The queues the registration resolved for this server's worker groups, as WarpServerRegistration does.
        var queues = _configuration.GetEffectiveWorkerGroups(_resolvedConfiguration.DefaultQueue)
            .Where(x => x.WorkerCount > 0)
            .SelectMany(x => x.Queues)
            .ToHashSet(StringComparer.Ordinal);

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
            await _check.RunAsync(context, _configuration.ServerId, queues, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stopped first: nothing to report.
        }
#pragma warning disable CA1031 // a report must never stop the host (a BackgroundService that throws does by default).
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogDebug(ex, "Warp did not check the job types of the unfinished jobs.");
        }
    }
}
