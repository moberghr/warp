using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Services;

namespace Warp.Worker.Services;

/// <summary>
/// Writes the process's accumulated <see cref="WarpCounterBuffer"/> increments out as <c>Counter</c>
/// rows for <see cref="CounterAggregator{TContext}"/> to fold.
/// <para>
/// A plain <see cref="BackgroundService"/> rather than an <c>IServerTask</c>, for the same reason as
/// <c>DroppedRecordReporter</c> (§8.32): the buffer is per-process, so every process must write out
/// its own and a cluster-wide lock would be actively wrong. No DB work when nothing is buffered.
/// </para>
/// <para>
/// This collapses the per-increment row write into one row per distinct key per interval. It does
/// not change what <c>CounterAggregator</c> sees — the rows are identical in shape, there are just
/// far fewer of them carrying larger values.
/// </para>
/// </summary>
internal sealed class CounterBufferFlusher<TContext> : BackgroundService
    where TContext : DbContext
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly WarpCounterBuffer _buffer;
    private readonly WarpServerConfiguration _configuration;
    private readonly ILogger<CounterBufferFlusher<TContext>> _logger;
    private readonly WarpStartupGate? _startupGate;

    public CounterBufferFlusher(
        IServiceScopeFactory scopeFactory,
        WarpCounterBuffer buffer,
        IOptions<WarpServerConfiguration> configuration,
        ILogger<CounterBufferFlusher<TContext>> logger,
        WarpStartupGate? startupGate = null)
    {
        _startupGate = startupGate;
        _scopeFactory = scopeFactory;
        _buffer = buffer;
        _configuration = configuration.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Not before the server is registered: with RequireDatabaseAtStartup off and the database unreachable at
        // startup, registration retries in the background and this loop starts when it succeeds.
        if (!await WarpStartupGate.WaitForServerAsync(_startupGate, stoppingToken))
        {
            return;
        }

        var interval = _configuration.CounterBufferFlushInterval;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, stoppingToken);

                // Not on the stopping token: a write that has already committed can still surface the
                // cancellation, the increments then go back into the buffer as if it had failed, and the final
                // flush in StopAsync writes them a second time (every counter of the interval doubled, seen on
                // CI). The stop waits for this write instead; the command timeout bounds it.
                await FlushOnceAsync(CancellationToken.None);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Never propagate: losing a metrics flush must not fault the host.
                _logger.LogError(ex, "Counter buffer flush failed");
            }
        }
    }

    /// <summary>
    /// Final flush on graceful shutdown, so an orderly stop loses nothing. An ungraceful exit still
    /// loses whatever accumulated since the last interval — the documented trade.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        try
        {
            await FlushOnceAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Final counter buffer flush failed during shutdown");
        }
    }

    internal async Task<int> FlushOnceAsync(CancellationToken ct)
    {
        if (_buffer.PendingKeyCount == 0)
        {
            return 0;
        }

        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

        return await CounterRows.WriteBufferedAsync(_buffer, context, ct);
    }
}
