using Microsoft.EntityFrameworkCore;
using Warp.Core.ClientObservability;
using Warp.Core.Data.Entities;
using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>Reads the setup of browser frontends (§8.27). Registered by <c>AddWarp</c>, so a dashboard-only process resolves it.</summary>
public interface IClientFrontendQueryService
{
    Task<ClientFrontendSetupModel> GetSetup(CancellationToken ct = default);
}

public sealed class ClientFrontendQueryService<TContext> : IClientFrontendQueryService
    where TContext : DbContext
{
    private const int MaxRejectionRows = 50;

    private readonly TimeSpan _rejectionWindow = TimeSpan.FromHours(24);
    private readonly DbContext _context;
    private readonly TimeProvider _timeProvider;
    private readonly ClientFrontends _frontends;

    public ClientFrontendQueryService(TContext context, TimeProvider timeProvider, ClientFrontends frontends)
        : this((DbContext)context, timeProvider, frontends)
    {
    }

    // The Warp context (rule 2.14): AddWarp passes IWarpContext.Context, which is not a TContext.
    internal ClientFrontendQueryService(DbContext context, TimeProvider timeProvider, ClientFrontends frontends)
    {
        _context = context;
        _timeProvider = timeProvider;
        _frontends = frontends;
    }

    public async Task<ClientFrontendSetupModel> GetSetup(CancellationToken ct = default)
        => new()
        {
            IngestPath = _frontends.IngestPath,
            Rejections = await GetRejectionsAsync(ct),
        };

    private async Task<List<ClientIngestRejectionModel>> GetRejectionsAsync(CancellationToken ct)
    {
        const string prefix = ClientIngestRejectionKeys.Prefix + ":";

        // The window ends in SQL: older rows are kept for months, as many as forged origins could add.
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var since = now - _rejectionWindow;
        var today = $":{MetricTiers.HourlyMarker}:{MetricTiers.Stamp(MetricTier.Daily, now, fineMinutes: 5)}-";
        var yesterday = $":{MetricTiers.HourlyMarker}:{MetricTiers.Stamp(MetricTier.Daily, since, fineMinutes: 5)}-";

        // Both tables: a count stays a Counter row until the aggregator folds it.
        var folded = await _context.Set<Statistic>()
            .Where(x => x.Key.StartsWith(prefix))
            .Where(x => x.Key.Contains(today) || x.Key.Contains(yesterday))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(ct);
        var pending = await _context.Set<Counter>()
            .Where(x => x.Key.StartsWith(prefix))
            .Where(x => x.Key.Contains(today) || x.Key.Contains(yesterday))
            .GroupBy(x => x.Key)
            .Select(x => new { x.Key, Value = x.Sum(y => (long)y.Value) })
            .ToListAsync(ct);

        var rows = new List<(ClientIngestRejection Reason, string Origin, DateTime Hour, long Value)>();
        foreach (var row in folded.Concat(pending))
        {
            if (ClientIngestRejectionKeys.TryParse(row.Key, out var reason, out var origin, out var hour) && hour > since)
            {
                rows.Add((reason, origin, hour, row.Value));
            }
        }

        return
        [
            .. rows
                .GroupBy(x => (x.Reason, x.Origin))
                .Select(x =>
                    new ClientIngestRejectionModel
                    {
                        Reason = x.Key.Reason,
                        Origin = x.Key.Origin,
                        Count = x.Sum(y => y.Value),
                        LastHour = x.Max(y => y.Hour),
                        IsAllowedNow = x.Key.Reason == ClientIngestRejection.OriginNotAllowed && _frontends.IsOriginAllowed(x.Key.Origin),
                    })
                .OrderByDescending(x => x.Count)
                .ThenBy(x => x.Origin, StringComparer.Ordinal)
                .Take(MaxRejectionRows),
        ];
    }
}
