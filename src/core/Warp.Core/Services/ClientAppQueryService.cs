using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Warp.Core.ClientObservability;
using Warp.Core.Data.Entities;
using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>Reads the frontend applications managed in the dashboard (§8.27). Registered by <c>AddWarp</c>, so a dashboard-only process resolves it.</summary>
public interface IClientAppQueryService
{
    /// <summary>All applications by name, or the one called <paramref name="name"/>, with their keys.</summary>
    Task<ClientAppsModel> GetApps(string? name = null, CancellationToken ct = default);
}

public sealed class ClientAppQueryService<TContext> : IClientAppQueryService
    where TContext : DbContext
{
    private readonly DbContext _context;
    private readonly WarpClientObservabilityOptions _options;
    private readonly bool _recordsClientEvents;

    public ClientAppQueryService(TContext context, IOptions<WarpClientObservabilityOptions> options, IClientObservabilityMarker? marker = null)
        : this((DbContext)context, options, marker)
    {
    }

    // The Warp context (rule 2.14): AddWarp passes IWarpContext.Context, which is not a TContext.
    internal ClientAppQueryService(DbContext context, IOptions<WarpClientObservabilityOptions> options, IClientObservabilityMarker? marker)
    {
        ArgumentNullException.ThrowIfNull(options);

        _context = context;
        _options = options.Value;
        _recordsClientEvents = marker is not null;
    }

    public async Task<ClientAppsModel> GetApps(string? name = null, CancellationToken ct = default)
    {
        var query = _context.Set<ClientApp>().AsNoTracking();
        if (name is not null)
        {
            query = query.Where(x => x.Name == name);
        }

        var apps = await query.ToListAsync(ct);
        var ids = apps.ConvertAll(x => x.Id);
        var keys = ids.Count == 0
            ? []
            : await _context.Set<ClientAppKey>()
                .AsNoTracking()
                .Where(x => ids.Contains(x.ClientAppId))
                .ToListAsync(ct);
        var keysByApp = keys.ToLookup(x => x.ClientAppId);

        return new ClientAppsModel
        {
            Apps =
            [
                .. apps
                    .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(x => ToModel(x, keysByApp[x.Id])),
            ],
            CodeKeys =
            [
                .. _options.IngestKeys
                    .Where(x => name is null || string.Equals(x.Value, name, StringComparison.Ordinal))
                    .OrderBy(x => x.Value, StringComparer.OrdinalIgnoreCase)
                    .Select(x =>
                        new ClientAppCodeKeyModel
                        {
                            Application = x.Value,
                            Key = x.Key,
                        }),
            ],
            PublicIngestUrl = ClientAppValidation.TryNormalizeIngestUrl(_options.PublicIngestUrl, out var url, out _) ? url : null,
            SuggestedIngestPath = _recordsClientEvents ? _options.IngestPath : null,
        };
    }

    private static ClientAppModel ToModel(ClientApp app, IEnumerable<ClientAppKey> keys)
        => new()
        {
            Id = app.Id,
            Name = app.Name,
            AllowedOrigins = ClientAppValidation.SplitOrigins(app.AllowedOrigins),
            IngestUrl = app.IngestUrl,
            CreatedAt = app.CreatedAt,
            CreatedBy = app.CreatedBy,
            Keys =
            [
                .. keys
                    .OrderByDescending(x => x.CreatedAt)
                    .ThenByDescending(x => x.Id)
                    .Select(x =>
                        new ClientAppKeyModel
                        {
                            Id = x.Id,
                            Key = x.Key,
                            Label = x.Label,
                            CreatedAt = x.CreatedAt,
                            CreatedBy = x.CreatedBy,
                            DisabledAt = x.DisabledAt,
                            DisabledBy = x.DisabledBy,
                            LastUsedAt = x.LastUsedAt,
                        }),
            ],
        };
}
