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

        // The window ends in SQL: older rows are kept for months, as many as forged origins could add. Hourly buckets that
        // overlap the last 24 hours, and the daily rows of those two days for a host that keeps hourly statistics less
        // than a day.
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var since = now - _rejectionWindow;
        var today = MetricTiers.Stamp(MetricTier.Daily, now, fineMinutes: 5);
        var yesterday = MetricTiers.Stamp(MetricTier.Daily, since, fineMinutes: 5);
        var hourlyToday = $":{MetricTiers.HourlyMarker}:{today}-";
        var hourlyYesterday = $":{MetricTiers.HourlyMarker}:{yesterday}-";
        var dailyToday = $":{MetricTiers.DailyMarker}:{today}";
        var dailyYesterday = $":{MetricTiers.DailyMarker}:{yesterday}";

        // Both tables in one statement, as the metric reads do: the aggregator moves a count from Counter to Statistic in
        // one transaction, and two reads could see it in neither. Under locking READ COMMITTED (SQL Server without RCSI)
        // a read that races the move can still see it in both, briefly.
        var read = await _context.Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith(prefix))
            .Where(x => x.Key.Contains(hourlyToday) || x.Key.Contains(hourlyYesterday) || x.Key.Contains(dailyToday) || x.Key.Contains(dailyYesterday))
            .Select(x =>
                new { x.Key, x.Value })
            .Concat(_context.Set<Counter>()
                .AsNoTracking()
                .Where(x => x.Key.StartsWith(prefix))
                .Where(x => x.Key.Contains(hourlyToday) || x.Key.Contains(hourlyYesterday))
                .Select(x =>
                    new { x.Key, Value = (long)x.Value }))
            .ToListAsync(ct);

        var rows = new List<(ClientIngestRejection Reason, string Origin, DateTime Hour, long Value)>();
        foreach (var row in read)
        {
            if (ClientIngestRejectionKeys.TryParse(row.Key, out var reason, out var origin, out var tier, out var bucketStart)
                && bucketStart + (tier == MetricTier.Daily ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1)) > since)
            {
                rows.Add((reason, origin, bucketStart, row.Value));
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
                        IsAllowedNow = x.Key.Reason == ClientIngestRejection.OriginNotAllowed
                            && _frontends.IsMapped
                            && _frontends.IsOriginAllowed(x.Key.Origin),
                    })
                .OrderByDescending(x => x.Count)
                .ThenBy(x => x.Origin, StringComparer.Ordinal)
                .Take(MaxRejectionRows),
        ];
    }
}
