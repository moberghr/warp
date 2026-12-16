using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core.Data.Entities;
using Warp.Core.Events;

namespace Warp.Core.ClientObservability;

/// <summary>
/// Keeps <see cref="ClientIngestKeyTable"/> in step with the keys managed in the dashboard (§8.27): loads them before the
/// host accepts requests, again when a change is signalled (made in this process, or announced by database push), and
/// every <c>KeyRefreshInterval</c>. It also writes back when keys were last used. A failed load keeps the last table, so
/// a database outage or a migration not applied yet never takes ingest down and never fails the host.
/// </summary>
internal sealed class ClientIngestKeyRefresher<TContext> : BackgroundService
    where TContext : DbContext
{
    private readonly TimeSpan _firstLoadBudget = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _lastUsedInterval = TimeSpan.FromMinutes(1);

    // Not disposed: the loop may still wait in it (§2.22).
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly ClientIngestKeyTable _table;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ServerTaskSignals<TContext> _signals;
    private readonly TimeProvider _timeProvider;
    private readonly WarpClientObservabilityOptions _options;
    private readonly ILogger<ClientIngestKeyRefresher<TContext>> _logger;
    private readonly Dictionary<int, long> _lastUsedWrites = [];
    private IDisposable? _subscription;
    private bool _isFailing;

    public ClientIngestKeyRefresher(
        ClientIngestKeyTable table,
        IServiceScopeFactory scopeFactory,
        ServerTaskSignals<TContext> signals,
        TimeProvider timeProvider,
        IOptions<WarpClientObservabilityOptions> options,
        ILogger<ClientIngestKeyRefresher<TContext>> logger)
    {
        _table = table;
        _scopeFactory = scopeFactory;
        _signals = signals;
        _timeProvider = timeProvider;
        _options = options.Value;
        _logger = logger;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        _subscription = _signals.Subscribe(ServerTaskSignal.ClientKeysChanged, Wake);

        // Awaited, because the web server starts after the hosted services: without it, a restarted process would refuse
        // every dashboard key until the first load ended.
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            budget.CancelAfter(_firstLoadBudget);
            await RefreshAsync(budget.Token);
            if (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                _isFailing = true;
                _logger.LogWarning("The client ingest keys managed in the dashboard were not loaded within {Budget}; they are refused until a later load succeeds.", _firstLoadBudget);
            }
        }

        await base.StartAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _subscription?.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = _options.KeyRefreshInterval > TimeSpan.FromSeconds(1) ? _options.KeyRefreshInterval : TimeSpan.FromSeconds(1);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await RefreshAsync(stoppingToken);
            await WriteLastUsedAsync(stoppingToken);
        }
    }

    internal async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;

            var keys = await context.Set<ClientAppKey>()
                .AsNoTracking()
                .Where(x => x.DisabledAt == null)
                .Select(x => new { x.Id, x.ClientAppId, x.Key })
                .ToListAsync(ct);
            var apps = keys.Count == 0
                ? []
                : await context.Set<ClientApp>()
                    .AsNoTracking()
                    .Select(x => new { x.Id, x.Name, x.AllowedOrigins })
                    .ToListAsync(ct);

            var byId = apps.ToDictionary(
                x => x.Id,
                x => (x.Name, Origins: ClientAppValidation.SplitOrigins(x.AllowedOrigins).ToFrozenSet(StringComparer.OrdinalIgnoreCase)));

            // Two reads: a key whose application was deleted in between has none, and is left out.
            _table.Replace(keys
                .Where(x => byId.ContainsKey(x.ClientAppId))
                .Select(x => KeyValuePair.Create(x.Key, new ClientIngestKey(byId[x.ClientAppId].Name, x.Id, byId[x.ClientAppId].Origins))));

            if (_isFailing)
            {
                _isFailing = false;
                _logger.LogInformation("The client ingest keys managed in the dashboard are loaded again.");
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The host is stopping, or the first load ran out of time, which StartAsync reports.
        }
        catch (Exception ex)
        {
            // Once per outage: this repeats every interval.
            if (!_isFailing)
            {
                _logger.LogWarning(ex, "Could not load the client ingest keys managed in the dashboard; keys from code and the last loaded ones stay in use. Is the migration with the client app tables applied?");
            }

            _isFailing = true;
        }
    }

    // A key's first use is written with the next refresh, so an operator sees a new snippet working; after that, at most
    // once per minute and key.
    internal async Task WriteLastUsedAsync(CancellationToken ct)
    {
        var used = _table.TakeUsed(x => !_lastUsedWrites.TryGetValue(x, out var written) || _timeProvider.GetElapsedTime(written) >= _lastUsedInterval);
        if (used.Count == 0)
        {
            return;
        }

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
            foreach (var (id, at) in used)
            {
                // Several ingest processes may share a key: never move the time back.
                await context.Set<ClientAppKey>()
                    .Where(x => x.Id == id)
                    .Where(x => x.LastUsedAt == null || x.LastUsedAt < at)
                    .ExecuteUpdateAsync(x => x.SetProperty(y => y.LastUsedAt, at), ct);
                _lastUsedWrites[id] = _timeProvider.GetTimestamp();
            }
        }
        catch (Exception ex)
        {
            // Informational only, and the next request with the key notes it again.
            _logger.LogDebug(ex, "Could not write when the client ingest keys were last used.");
        }
    }

    private void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A refresh is already due.
        }
    }
}
