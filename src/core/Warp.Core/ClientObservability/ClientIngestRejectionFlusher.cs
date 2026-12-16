using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core.Data.Entities;
using Warp.Core.Observability;

namespace Warp.Core.ClientObservability;

/// <summary>Stores the counts of refused ingest requests (§8.27), per process. No database work while nothing was refused.</summary>
internal sealed class ClientIngestRejectionFlusher<TContext> : BackgroundService
    where TContext : DbContext
{
    private readonly TimeSpan _interval = TimeSpan.FromSeconds(15);
    private readonly ClientIngestRejections _rejections;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly WarpClientObservabilityOptions _options;
    private readonly ILogger<ClientIngestRejectionFlusher<TContext>> _logger;

    public ClientIngestRejectionFlusher(
        ClientIngestRejections rejections,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        IOptions<WarpClientObservabilityOptions> options,
        ILogger<ClientIngestRejectionFlusher<TContext>> logger)
    {
        _rejections = rejections;
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _options = options.Value;
        _logger = logger;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await FlushAsync(cancellationToken);
    }

    internal async Task FlushAsync(CancellationToken ct)
    {
        var counts = _rejections.Drain();

        // Otel-only writes no counters (§8.24); the meter has the count.
        if (counts.Count == 0 || _options.Sink is not (RecordingSink.Database or RecordingSink.Both))
        {
            return;
        }

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            context.Set<Counter>().AddRange(counts.Select(x =>
                new Counter
                {
                    Key = ClientIngestRejectionKeys.Build(x.Key.Reason, x.Key.Origin, now),
                    Value = x.Value,
                }));
            await context.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            // Bounded by the number of reasons and origins, so keeping them for the next round costs little.
            _rejections.PutBack(counts);
            _logger.LogDebug(ex, "Could not store the refused client ingest requests; they are kept for the next attempt.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_interval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await FlushAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
    }
}
